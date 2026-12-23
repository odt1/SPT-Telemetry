using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Shared.Analysis;

/// <summary>
/// Pure C# universal time-series decomposition over FrameRow streams:
/// percentiles, warmup/steady splits, scoped splits, 2s stage step-change detection,
/// discrete micro-stutter & hitch periodic chains, continuous 0.5-10 Hz autocorrelation/DFT
/// wave detection with stage attribution, pacing metrics, top spikes, and draw-call covariate diffs.
/// </summary>
public static class SignalAnalyzer
{
    public static double PercentileSorted(IReadOnlyList<double> sorted, double q)
    {
        if (sorted == null || sorted.Count == 0) return 0.0;
        if (sorted.Count == 1) return sorted[0];
        double pos = q * (sorted.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(sorted.Count - 1, (int)Math.Ceiling(pos));
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]);
    }

    public static double Median(List<double> values)
    {
        if (values == null || values.Count == 0) return 0.0;
        values.Sort();
        return PercentileSorted(values, 0.50);
    }

    public static FrameSummaryDto SummarizeFrames(IReadOnlyList<FrameRow> allRows, int? fpsLimit = null)
    {
        var dto = new FrameSummaryDto();
        if (allRows == null || allRows.Count == 0) return dto;

        var rows = new List<FrameRow>(allRows.Count);
        for (int i = 0; i < allRows.Count; i++)
        {
            double dt = allRows[i].DtMs;
            if (allRows[i].IsSettle == 0 && dt > 0.0 && !double.IsNaN(dt) && !double.IsInfinity(dt))
                rows.Add(allRows[i]);
        }
        if (rows.Count == 0)
        {
            for (int i = 0; i < allRows.Count; i++)
            {
                double dt = allRows[i].DtMs;
                if (dt > 0.0 && !double.IsNaN(dt) && !double.IsInfinity(dt))
                    rows.Add(allRows[i]);
            }
        }
        if (rows.Count == 0) return dto;

        dto.Count = rows.Count;
        double minT = rows[0].TimeS;
        double maxT = rows[rows.Count - 1].TimeS;
        dto.DurationSec = Math.Round(Math.Max(0.0, maxT - minT), 2);

        var dts = new List<double>(rows.Count);
        var mainThreads = new List<double>();
        var renderThreads = new List<double>();
        var gpuClocks = new List<double>();
        var pwLow = new List<double>();
        var pwHigh = new List<double>();
        var absDeltas = new List<double>();
        var unscopedDts = new List<double>();
        var scopedDts = new List<double>();
        var warmupDts = new List<double>();
        var steadyDts = new List<double>();

        double sumDt = 0.0;
        double sumEarly = 0.0, sumFixed = 0.0, sumUpdate = 0.0, sumPrelate = 0.0, sumPostlate = 0.0, sumPw = 0.0;
        int nEarly = 0, nFixed = 0, nUpdate = 0, nPrelate = 0, nPostlate = 0, nPw = 0;
        double sumMainCam = 0.0, sumOpticCam = 0.0, sumOtherCam = 0.0;
        double sumDraws = 0.0, sumSetpass = 0.0, sumShadows = 0.0, sumBots = 0.0, sumBotsVisible = 0.0, sumDormant = 0.0, sumPhys = 0.0, sumGpuUtil = 0.0;
        int nDraws = 0, nSetpass = 0, nDormant = 0, nPhys = 0, nGpuUtil = 0;
        int maxGpuTemp = -1;
        int gcFrames = 0;
        int fpsCapHits = 0;
        double capTargetMs = (fpsLimit.HasValue && fpsLimit.Value > 10) ? (1000.0 / fpsLimit.Value) : -1.0;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            dts.Add(r.DtMs);
            sumDt += r.DtMs;
            if (r.GcGen0Delta > 0) gcFrames++;
            if (r.MainThreadMs >= 0.0) mainThreads.Add(r.MainThreadMs);
            if (r.RenderThreadMs >= 0.0) renderThreads.Add(r.RenderThreadMs);
            if (r.StageEarlyMs >= 0.0) { sumEarly += r.StageEarlyMs; nEarly++; }
            if (r.StageFixedMs >= 0.0) { sumFixed += r.StageFixedMs; nFixed++; }
            if (r.StageUpdateMs >= 0.0) { sumUpdate += r.StageUpdateMs; nUpdate++; }
            if (r.StagePrelateMs >= 0.0) { sumPrelate += r.StagePrelateMs; nPrelate++; }
            if (r.StagePostlateMs >= 0.0) { sumPostlate += r.StagePostlateMs; nPostlate++; }
            if (r.StagePresentWaitMs >= 0.0)
            {
                sumPw += r.StagePresentWaitMs;
                nPw++;
                if (r.StagePresentWaitMs < 1.0) pwLow.Add(r.StagePresentWaitMs);
                else if (r.StagePresentWaitMs >= 2.0) pwHigh.Add(r.StagePresentWaitMs);
            }

            sumMainCam += r.MainTotalMs;
            sumOpticCam += r.OpticTotalMs;
            sumOtherCam += r.OtherCamsMs;
            if (r.DrawCalls >= 0) { sumDraws += r.DrawCalls; nDraws++; }
            if (r.Setpass >= 0) { sumSetpass += r.Setpass; nSetpass++; }
            sumShadows += r.ShadowCasters;
            sumBots += r.BotsAlive;
            if (r.BotsVisible > 0) sumBotsVisible += r.BotsVisible;
            if (r.BotsDormant >= 0) { sumDormant += r.BotsDormant; nDormant++; }
            if (r.PhysicsBodies >= 0) { sumPhys += r.PhysicsBodies; nPhys++; }
            if (r.GpuUtilPct >= 0) { sumGpuUtil += r.GpuUtilPct; nGpuUtil++; }
            if (r.GpuClockMhz > 0) gpuClocks.Add(r.GpuClockMhz);
            if (r.GpuTempC > maxGpuTemp) maxGpuTemp = r.GpuTempC;

            if (r.IsScoped > 0) scopedDts.Add(r.DtMs);
            else unscopedDts.Add(r.DtMs);

            if (dto.DurationSec >= 30.0)
            {
                if (r.TimeS - minT <= 15.0) warmupDts.Add(r.DtMs);
                else steadyDts.Add(r.DtMs);
            }

            if (capTargetMs > 0.0 && Math.Abs(r.DtMs - capTargetMs) <= 0.5)
                fpsCapHits++;

            if (i > 0)
                absDeltas.Add(Math.Abs(r.DtMs - rows[i - 1].DtMs));
        }

        dts.Sort();
        dto.MeanDtMs = Math.Round(sumDt / rows.Count, 3);
        dto.P50DtMs = Math.Round(PercentileSorted(dts, 0.50), 3);
        dto.P95DtMs = Math.Round(PercentileSorted(dts, 0.95), 3);
        dto.P99DtMs = Math.Round(PercentileSorted(dts, 0.99), 3);
        dto.MaxDtMs = Math.Round(dts[dts.Count - 1], 3);
        dto.FpsP50 = dto.P50DtMs > 0.0 ? Math.Round(1000.0 / dto.P50DtMs, 1) : 0.0;
        dto.FpsP95 = dto.P95DtMs > 0.0 ? Math.Round(1000.0 / dto.P95DtMs, 1) : 0.0;
        dto.GcGen0Frames = gcFrames;

        if (mainThreads.Count > 0) dto.MainThreadP50Ms = Math.Round(Median(mainThreads), 3);
        if (renderThreads.Count > 0) dto.RenderThreadP50Ms = Math.Round(Median(renderThreads), 3);
        if (nEarly > 0) dto.StageEarlyMeanMs = Math.Round(sumEarly / nEarly, 3);
        if (nFixed > 0) dto.StageFixedMeanMs = Math.Round(sumFixed / nFixed, 3);
        if (nUpdate > 0) dto.StageUpdateMeanMs = Math.Round(sumUpdate / nUpdate, 3);
        if (nPrelate > 0) dto.StagePrelateMeanMs = Math.Round(sumPrelate / nPrelate, 3);
        if (nPostlate > 0) dto.StagePostlateMeanMs = Math.Round(sumPostlate / nPostlate, 3);
        if (nPw > 0) dto.StagePresentWaitMeanMs = Math.Round(sumPw / nPw, 3);

        dto.MainCamMeanMs = Math.Round(sumMainCam / rows.Count, 3);
        dto.OpticCamMeanMs = Math.Round(sumOpticCam / rows.Count, 3);
        dto.OtherCamsMeanMs = Math.Round(sumOtherCam / rows.Count, 3);
        if (nDraws > 0) dto.DrawCallsMean = Math.Round(sumDraws / nDraws, 1);
        if (nSetpass > 0) dto.SetpassMean = Math.Round(sumSetpass / nSetpass, 1);
        dto.ShadowCastersMean = Math.Round(sumShadows / rows.Count, 1);
        dto.BotsAliveMean = Math.Round(sumBots / rows.Count, 1);
        if (sumBotsVisible > 0) dto.BotsVisibleMean = Math.Round(sumBotsVisible / rows.Count, 1);
        if (nDormant > 0) dto.BotsDormantMean = Math.Round(sumDormant / nDormant, 1);
        if (nPhys > 0) dto.PhysicsBodiesMean = Math.Round(sumPhys / nPhys, 2);
        if (nGpuUtil > 0) dto.GpuUtilMeanPct = Math.Round(sumGpuUtil / nGpuUtil, 1);
        if (gpuClocks.Count > 0) dto.GpuClockMedianMhz = Math.Round(Median(gpuClocks), 0);
        if (maxGpuTemp > 0) dto.GpuTempMaxC = maxGpuTemp;

        if (warmupDts.Count >= 30 && steadyDts.Count >= 30)
        {
            warmupDts.Sort();
            steadyDts.Sort();
            dto.WarmupP50Ms = Math.Round(PercentileSorted(warmupDts, 0.50), 3);
            dto.WarmupP95Ms = Math.Round(PercentileSorted(warmupDts, 0.95), 3);
            dto.SteadyP50Ms = Math.Round(PercentileSorted(steadyDts, 0.50), 3);
            dto.SteadyP95Ms = Math.Round(PercentileSorted(steadyDts, 0.95), 3);
        }

        if (capTargetMs > 0.0)
            dto.FpsCapSaturationPct = Math.Round(100.0 * fpsCapHits / rows.Count, 1);

        if (nPw >= 20)
        {
            dto.PresentWaitHighSharePct = Math.Round(100.0 * pwHigh.Count / nPw, 1);
            if (pwLow.Count > 0) dto.PresentWaitLowMedianMs = Math.Round(Median(pwLow), 3);
            if (pwHigh.Count > 0) dto.PresentWaitHighMedianMs = Math.Round(Median(pwHigh), 3);
        }

        if (absDeltas.Count >= 20)
        {
            dto.SawtoothMedianDeltaMs = Math.Round(Median(absDeltas), 3);
            dto.SawtoothLag1Autocorr = Math.Round(ComputeLag1Autocorr(rows, dto.P95DtMs), 3);
        }

        if (unscopedDts.Count >= 20 && scopedDts.Count >= 20)
        {
            unscopedDts.Sort();
            scopedDts.Sort();
            double u50 = PercentileSorted(unscopedDts, 0.50);
            double s50 = PercentileSorted(scopedDts, 0.50);
            dto.ScopedSplit = new ScopedSplitDto
            {
                UnscopedCount = unscopedDts.Count,
                UnscopedP50Ms = Math.Round(u50, 3),
                UnscopedP95Ms = Math.Round(PercentileSorted(unscopedDts, 0.95), 3),
                ScopedCount = scopedDts.Count,
                ScopedP50Ms = Math.Round(s50, 3),
                ScopedP95Ms = Math.Round(PercentileSorted(scopedDts, 0.95), 3),
                DeltaP50Ms = Math.Round(s50 - u50, 3)
            };
        }

        return dto;
    }

    private static double ComputeLag1Autocorr(IReadOnlyList<FrameRow> rows, double clampMax)
    {
        int n = rows.Count;
        if (n < 10) return 0.0;
        double mean = 0.0;
        for (int i = 0; i < n; i++) mean += Math.Min(rows[i].DtMs, clampMax);
        mean /= n;

        double num = 0.0, den = 0.0;
        for (int i = 0; i < n; i++)
        {
            double x = Math.Min(rows[i].DtMs, clampMax) - mean;
            den += x * x;
            if (i > 0)
            {
                double xp = Math.Min(rows[i - 1].DtMs, clampMax) - mean;
                num += x * xp;
            }
        }
        return den > 1e-9 ? num / den : 0.0;
    }

    /// <summary>
    /// Bins dt_ms and PlayerLoop stages into 2s buckets and detects sustained regime step shifts
    /// along with simultaneous deltas in physics_bodies, bots_alive, draw_calls, clouds, and is_scoped.
    /// </summary>
    public static List<StepTransitionDto> DetectStageStepChanges(
        IReadOnlyList<FrameRow> rows,
        double binSec = 2.0,
        double minDeltaMs = 1.5,
        int minHoldBins = 2)
    {
        var results = new List<StepTransitionDto>();
        if (rows == null || rows.Count < 60 || binSec <= 0.1) return results;

        double t0 = rows[0].TimeS;
        var bins = new List<BinAgg>();
        int curBinIdx = -1;
        BinAgg cur = null;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.IsSettle != 0 || r.DtMs <= 0.0) continue;
            int bi = (int)Math.Floor((r.TimeS - t0) / binSec);
            if (bi < 0) bi = 0;
            if (bi != curBinIdx)
            {
                if (cur != null && cur.Dt.Count >= 5) bins.Add(cur);
                curBinIdx = bi;
                cur = new BinAgg { StartTimeS = t0 + bi * binSec, FirstFrame = r.Frame };
            }
            cur.Dt.Add(r.DtMs);
            if (r.StageUpdateMs >= 0) cur.Update.Add(r.StageUpdateMs);
            if (r.StagePrelateMs >= 0) cur.Prelate.Add(r.StagePrelateMs);
            if (r.StagePostlateMs >= 0) cur.Postlate.Add(r.StagePostlateMs);
            if (r.StagePresentWaitMs >= 0) cur.PresentWait.Add(r.StagePresentWaitMs);
            cur.OtherCams.Add(r.OtherCamsMs);
            cur.Draws.Add(r.DrawCalls);
            cur.Bots.Add(r.BotsAlive);
            if (r.PhysicsBodies >= 0) cur.Phys.Add(r.PhysicsBodies);
            cur.Clouds.Add(r.Clouds);
            cur.ScopedSum += r.IsScoped > 0 ? 1 : 0;
        }
        if (cur != null && cur.Dt.Count >= 5) bins.Add(cur);
        if (bins.Count < minHoldBins * 2 + 1) return results;

        foreach (var b in bins) b.FinalizeMedians();

        (string Name, Func<BinAgg, double?> Getter)[] series =
        {
            ("dt_ms", b => b.MedDt),
            ("stage_update_ms", b => b.MedUpdate),
            ("stage_prelate_ms", b => b.MedPrelate),
            ("stage_postlate_ms", b => b.MedPostlate),
            ("stage_present_wait_ms", b => b.MedPresentWait),
            ("other_cams_ms", b => b.MedOtherCams)
        };

        foreach (var (metricName, getter) in series)
        {
            int lastHitBin = -minHoldBins - 1;
            for (int k = minHoldBins; k <= bins.Count - minHoldBins; k++)
            {
                if (k - lastHitBin < minHoldBins) continue;
                var before = new List<double>(minHoldBins);
                var after = new List<double>(minHoldBins);
                for (int j = k - minHoldBins; j < k; j++)
                {
                    var v = getter(bins[j]);
                    if (v.HasValue) before.Add(v.Value);
                }
                for (int j = k; j < k + minHoldBins; j++)
                {
                    var v = getter(bins[j]);
                    if (v.HasValue) after.Add(v.Value);
                }
                if (before.Count < minHoldBins || after.Count < minHoldBins) continue;

                double bMed = Median(before);
                double aMed = Median(after);
                double delta = aMed - bMed;
                if (Math.Abs(delta) < minDeltaMs) continue;

                // Require both sides to stay separated (not a single outlier bin)
                double bSpread = before[before.Count - 1] - before[0];
                double aSpread = after[after.Count - 1] - after[0];
                if (Math.Max(bSpread, aSpread) > Math.Abs(delta) * 0.9) continue;

                // Ensure every bin on the after side moved in the same direction
                bool consistent = true;
                for (int j = 0; j < after.Count; j++)
                {
                    if (delta > 0 && after[j] < bMed + minDeltaMs * 0.55) { consistent = false; break; }
                    if (delta < 0 && after[j] > bMed - minDeltaMs * 0.55) { consistent = false; break; }
                }
                if (!consistent) continue;

                var corr = new List<string>();
                double dPhys = bins[k].MedPhys - bins[k - 1].MedPhys;
                if (bins[k].Phys.Count > 0 && bins[k - 1].Phys.Count > 0 && Math.Abs(dPhys) >= 0.5)
                    corr.Add(FormattableString.Invariant($"physics_bodies {bins[k - 1].MedPhys:F0}->{bins[k].MedPhys:F0}"));
                double dBots = bins[k].MedBots - bins[k - 1].MedBots;
                if (Math.Abs(dBots) >= 1.0)
                    corr.Add(FormattableString.Invariant($"bots_alive {bins[k - 1].MedBots:F0}->{bins[k].MedBots:F0}"));
                double dDraws = bins[k].MedDraws - bins[k - 1].MedDraws;
                if (Math.Abs(dDraws) >= 200.0)
                    corr.Add(FormattableString.Invariant($"draw_calls {bins[k - 1].MedDraws:F0}->{bins[k].MedDraws:F0}"));
                if (Math.Abs(bins[k].ScopedFrac - bins[k - 1].ScopedFrac) >= 0.4)
                    corr.Add(FormattableString.Invariant($"scoped {bins[k - 1].ScopedFrac:P0}->{bins[k].ScopedFrac:P0}"));
                if (Math.Abs(bins[k].MedClouds - bins[k - 1].MedClouds) >= 0.15)
                    corr.Add(FormattableString.Invariant($"clouds {bins[k - 1].MedClouds:F2}->{bins[k].MedClouds:F2}"));

                results.Add(new StepTransitionDto
                {
                    TimeS = Math.Round(bins[k].StartTimeS, 2),
                    Frame = bins[k].FirstFrame,
                    Metric = metricName,
                    BeforeMedianMs = Math.Round(bMed, 3),
                    AfterMedianMs = Math.Round(aMed, 3),
                    DeltaMs = Math.Round(delta, 3),
                    CorrelatedChanges = string.Join(", ", corr)
                });
                lastHitBin = k;
            }
        }

        results.Sort((a, b) => a.TimeS.CompareTo(b.TimeS));
        return results;
    }

    /// <summary>
    /// Detects repeating discrete spike chains across both major-hitch (>= max(50, 2.5*med))
    /// and high-FPS micro-stutter (>= max(20, 2.5*med) when med < 12 ms) bands.
    /// </summary>
    public static List<PeriodicSpikeChainDto> DetectPeriodicSpikeChains(IReadOnlyList<FrameRow> rows)
    {
        var chains = new List<PeriodicSpikeChainDto>();
        if (rows == null || rows.Count < 100) return chains;

        var dts = new List<double>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSettle == 0 && rows[i].DtMs > 0) dts.Add(rows[i].DtMs);
        }
        if (dts.Count < 100) return chains;
        double med = Median(dts);

        double majorThresh = Math.Max(50.0, 2.5 * med);
        TryFindChain(rows, majorThresh, "hitch", chains);

        if (med < 12.0)
        {
            double microThresh = Math.Max(20.0, 2.5 * med);
            if (microThresh < majorThresh - 5.0)
            {
                int prevCount = chains.Count;
                TryFindChain(rows, microThresh, "micro", chains);
                // Deduplicate if the exact same period was already reported in the hitch band
                if (chains.Count > prevCount && prevCount > 0)
                {
                    var latest = chains[chains.Count - 1];
                    if (chains.Take(prevCount).Any(c => Math.Abs(c.PeriodSec - latest.PeriodSec) / Math.Max(0.1, c.PeriodSec) < 0.12))
                        chains.RemoveAt(chains.Count - 1);
                }
            }
        }

        return chains;
    }

    private static void TryFindChain(IReadOnlyList<FrameRow> rows, double threshMs, string band, List<PeriodicSpikeChainDto> dest)
    {
        var spikeTimes = new List<double>();
        var spikeVals = new List<double>();
        double lastT = -999.0;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.IsSettle != 0 || r.DtMs < threshMs) continue;
            // Cluster spikes within 0.35s into a single event
            if (spikeVals.Count > 0 && r.TimeS - lastT < 0.35)
            {
                if (r.DtMs > spikeVals[spikeVals.Count - 1])
                    spikeVals[spikeVals.Count - 1] = r.DtMs;
                continue;
            }
            spikeTimes.Add(r.TimeS);
            spikeVals.Add(r.DtMs);
            lastT = r.TimeS;
        }
        if (spikeTimes.Count < 4) return;

        var intervals = new List<double>(spikeTimes.Count - 1);
        for (int i = 1; i < spikeTimes.Count; i++)
        {
            double dt = spikeTimes[i] - spikeTimes[i - 1];
            if (dt >= 0.8 && dt <= 90.0) intervals.Add(dt);
        }
        if (intervals.Count < 3) return;

        var sortedIv = new List<double>(intervals);
        double medIv = Median(sortedIv);
        if (medIv < 0.8) return;

        // Filter to inlier intervals within +/- 20% of median period
        var inliers = new List<double>();
        for (int i = 0; i < intervals.Count; i++)
        {
            if (Math.Abs(intervals[i] - medIv) <= medIv * 0.20)
                inliers.Add(intervals[i]);
        }
        if (inliers.Count < 3 || (double)inliers.Count / intervals.Count < 0.55) return;

        double mean = inliers.Average();
        double varSum = 0.0;
        for (int i = 0; i < inliers.Count; i++) varSum += (inliers[i] - mean) * (inliers[i] - mean);
        double std = Math.Sqrt(varSum / inliers.Count);
        double cvPct = mean > 1e-6 ? 100.0 * std / mean : 999.0;
        if (cvPct > 12.0) return;

        dest.Add(new PeriodicSpikeChainDto
        {
            Band = band,
            ThresholdMs = Math.Round(threshMs, 1),
            Count = spikeTimes.Count,
            PeriodSec = Math.Round(mean, 2),
            CvPct = Math.Round(cvPct, 1),
            MedianSpikeMs = Math.Round(Median(spikeVals), 1)
        });
    }

    /// <summary>
    /// Continuous sub-hitch periodic frame-time cadence detector (0.5 Hz .. 10 Hz) using
    /// uniform 10 ms resampling, detrending, normalized autocorrelation, and first/second-half
    /// persistence gating. Identifies which PlayerLoop stage carries the wave.
    /// </summary>
    public static List<PeriodicWaveDto> DetectPeriodicCadence(
        IReadOnlyList<FrameRow> rows,
        double minDurationSec = 20.0,
        int minSamples = 400,
        double minAutocorr = 0.35,
        double minPeakToPeakMs = 0.5)
    {
        var waves = new List<PeriodicWaveDto>();
        if (rows == null || rows.Count < minSamples) return waves;

        var valid = new List<FrameRow>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSettle == 0 && rows[i].DtMs > 0) valid.Add(rows[i]);
        }
        if (valid.Count < minSamples) return waves;
        double spanSec = valid[valid.Count - 1].TimeS - valid[0].TimeS;
        if (spanSec < minDurationSec) return waves;

        (string Name, Func<FrameRow, double> Getter)[] channels =
        {
            ("main_thread_ms", r => r.MainThreadMs >= 0 ? r.MainThreadMs : r.DtMs),
            ("render_thread_ms", r => r.RenderThreadMs)
        };

        (string StageName, Func<FrameRow, double> Getter)[] stages =
        {
            ("stage_update_ms", r => r.StageUpdateMs),
            ("stage_prelate_ms", r => r.StagePrelateMs),
            ("stage_postlate_ms", r => r.StagePostlateMs),
            ("stage_present_wait_ms", r => r.StagePresentWaitMs)
        };

        foreach (var (chName, getter) in channels)
        {
            if (!TryAnalyzeChannelWave(valid, getter, minAutocorr, minPeakToPeakMs, out var wave))
                continue;

            wave.Metric = chName;

            // Identify which PlayerLoop stage carries the strongest modulation at the detected period
            double bestStageScore = 0.18;
            string bestStage = "spread";
            int lagBins = Math.Max(10, (int)Math.Round(wave.PeriodMs / 10.0));
            foreach (var (stName, stGetter) in stages)
            {
                double score = EvaluateLagAutocorrOnChannel(valid, stGetter, lagBins);
                if (score > bestStageScore)
                {
                    bestStageScore = score;
                    bestStage = stName;
                }
            }
            wave.DominantStage = bestStage;
            waves.Add(wave);
        }

        return waves;
    }

    private static bool TryAnalyzeChannelWave(
        IReadOnlyList<FrameRow> rows,
        Func<FrameRow, double> getter,
        double minAutocorr,
        double minPeakToPeakMs,
        out PeriodicWaveDto wave)
    {
        wave = null;
        double[] grid = ResampleAndDetrend(rows, getter, out double clampP95);
        if (grid == null || grid.Length < 1500) return false; // >= 15 s at 100 Hz

        const double dtBinMs = 10.0;
        const int minLag = 10;  // 100 ms = 10 Hz
        const int maxLag = 200; // 2000 ms = 0.5 Hz

        double bestR = -1.0;
        int bestLag = -1;
        var lagScores = new double[maxLag - minLag + 1];

        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double r = NormalizedAutocorr(grid, 0, grid.Length, lag);
            lagScores[lag - minLag] = r;
            if (r > bestR)
            {
                bestR = r;
                bestLag = lag;
            }
        }

        if (bestLag < 0 || bestR < minAutocorr) return false;

        // Refine period using highest harmonic peak when bestLag is a multiple (2x..6x) of a shorter fundamental
        double refinedLag = bestLag;
        int harmonicDiv = 1;
        if (bestLag > minLag && bestLag < maxLag)
        {
            double y0 = lagScores[bestLag - 1 - minLag];
            double y1 = lagScores[bestLag - minLag];
            double y2 = lagScores[bestLag + 1 - minLag];
            double denom = y0 - 2.0 * y1 + y2;
            if (Math.Abs(denom) > 1e-9)
                refinedLag += Math.Clamp(0.5 * (y0 - y2) / denom, -0.5, 0.5);
        }

        for (int div = 6; div >= 2; div--)
        {
            int cand = (int)Math.Round(refinedLag / div);
            if (cand >= minLag && cand <= maxLag)
            {
                double rCand = lagScores[cand - minLag];
                if (rCand >= bestR * 0.78 && rCand >= minAutocorr * 0.90)
                {
                    harmonicDiv = div;
                    bestLag = cand;
                    bestR = rCand;
                    break;
                }
            }
        }
        refinedLag /= harmonicDiv;

        // First-half / second-half persistence gate (prevents transient camera pans from false-positiving)
        int mid = grid.Length / 2;
        double rFirst = NormalizedAutocorr(grid, 0, mid, bestLag);
        double rSecond = NormalizedAutocorr(grid, mid, grid.Length, bestLag);
        if (rFirst < minAutocorr * 0.55 || rSecond < minAutocorr * 0.55) return false;

        // Phase-drift-immune peak-to-peak amplitude: 2*sqrt(2)*rms*sqrt(autocorr) (exact for periodic component)
        double sumSq = 0.0;
        for (int i = 0; i < grid.Length; i++) sumSq += grid[i] * grid[i];
        double rms = Math.Sqrt(sumSq / grid.Length);
        double p2p = 2.0 * Math.Sqrt(2.0) * rms * Math.Sqrt(Math.Max(0.0, bestR));
        if (p2p < minPeakToPeakMs) return false;

        double periodMs = refinedLag * dtBinMs;
        double freqHz = 1000.0 / periodMs;

        wave = new PeriodicWaveDto
        {
            PeriodMs = Math.Round(periodMs, 2),
            FrequencyHz = Math.Round(freqHz, 4),
            PeakToPeakMs = Math.Round(p2p, 2),
            AutocorrScore = Math.Round(bestR, 3)
        };
        return true;
    }

    private static double EvaluateLagAutocorrOnChannel(IReadOnlyList<FrameRow> rows, Func<FrameRow, double> getter, int lagBins)
    {
        double[] grid = ResampleAndDetrend(rows, getter, out _);
        if (grid == null || grid.Length < lagBins * 4) return 0.0;
        return NormalizedAutocorr(grid, 0, grid.Length, lagBins);
    }

    private static double[] ResampleAndDetrend(IReadOnlyList<FrameRow> rows, Func<FrameRow, double> getter, out double clampP95)
    {
        clampP95 = 0.0;
        var vals = new List<double>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            double v = getter(rows[i]);
            if (v >= 0.0 && !double.IsNaN(v) && !double.IsInfinity(v)) vals.Add(v);
        }
        if (vals.Count < 200) return null;

        var sorted = new List<double>(vals);
        sorted.Sort();
        clampP95 = PercentileSorted(sorted, 0.95);
        double clampFloor = PercentileSorted(sorted, 0.02);

        double t0 = rows[0].TimeS;
        double tEnd = rows[rows.Count - 1].TimeS;
        const double dtBinSec = 0.01; // 100 Hz uniform grid
        int nBins = (int)Math.Floor((tEnd - t0) / dtBinSec);
        if (nBins < 1500 || nBins > 60000) return null;

        var sums = new double[nBins];
        var counts = new int[nBins];
        for (int i = 0; i < rows.Count; i++)
        {
            double v = getter(rows[i]);
            if (v < 0.0 || double.IsNaN(v) || double.IsInfinity(v)) continue;
            int idx = (int)Math.Floor((rows[i].TimeS - t0) / dtBinSec);
            if (idx < 0 || idx >= nBins) continue;
            double clamped = Math.Min(clampP95, Math.Max(clampFloor, v));
            sums[idx] += clamped;
            counts[idx]++;
        }

        // Fill empty bins by linear interpolation from neighbors
        var grid = new double[nBins];
        int lastValid = -1;
        for (int i = 0; i < nBins; i++)
        {
            if (counts[i] > 0)
            {
                grid[i] = sums[i] / counts[i];
                if (lastValid >= 0 && i - lastValid > 1)
                {
                    double a = grid[lastValid], b = grid[i];
                    int gap = i - lastValid;
                    for (int g = 1; g < gap; g++)
                        grid[lastValid + g] = a + (b - a) * g / gap;
                }
                else if (lastValid < 0 && i > 0)
                {
                    for (int g = 0; g < i; g++) grid[g] = grid[i];
                }
                lastValid = i;
            }
        }
        if (lastValid < 0) return null;
        for (int i = lastValid + 1; i < nBins; i++) grid[i] = grid[lastValid];

        // Subtract 1.0s moving average to detrend slow camera-pan drift without erasing 0.5-10 Hz waves
        const int halfWin = 50; // 0.5 s each side = 1.0 s window
        var prefix = new double[nBins + 1];
        for (int i = 0; i < nBins; i++) prefix[i + 1] = prefix[i] + grid[i];

        var detrended = new double[nBins];
        for (int i = 0; i < nBins; i++)
        {
            int lo = Math.Max(0, i - halfWin);
            int hi = Math.Min(nBins, i + halfWin + 1);
            double localMean = (prefix[hi] - prefix[lo]) / (hi - lo);
            detrended[i] = grid[i] - localMean;
        }
        return detrended;
    }

    private static double NormalizedAutocorr(double[] x, int start, int end, int lag)
    {
        int n = end - start;
        if (n <= lag + 4) return 0.0;
        double num = 0.0, denA = 0.0, denB = 0.0;
        for (int i = start; i < end - lag; i++)
        {
            double a = x[i];
            double b = x[i + lag];
            num += a * b;
            denA += a * a;
            denB += b * b;
        }
        double denom = Math.Sqrt(denA * denB);
        return denom > 1e-12 ? num / denom : 0.0;
    }

    public static List<SpikeRowDto> ExtractTopSpikes(IReadOnlyList<FrameRow> rows, int topN = 5, double minDtMs = 30.0)
    {
        var list = new List<SpikeRowDto>();
        if (rows == null || rows.Count == 0) return list;

        var candidates = new List<FrameRow>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSettle == 0 && rows[i].DtMs >= minDtMs)
                candidates.Add(rows[i]);
        }
        candidates.Sort((a, b) => b.DtMs.CompareTo(a.DtMs));

        for (int i = 0; i < Math.Min(topN, candidates.Count); i++)
        {
            var r = candidates[i];
            string hint = r.GcGen0Delta > 0
                ? "GC Gen0"
                : (r.StagePresentWaitMs > r.DtMs * 0.5 ? "PresentWait/GPU"
                : (r.StageUpdateMs > r.DtMs * 0.5 ? "Update"
                : (r.StagePostlateMs > r.DtMs * 0.5 ? "PostLate/Render"
                : (r.StagePrelateMs > r.DtMs * 0.5 ? "PreLate/Anim" : "Mixed"))));

            list.Add(new SpikeRowDto
            {
                Frame = r.Frame,
                TimeS = Math.Round(r.TimeS, 2),
                DtMs = Math.Round(r.DtMs, 2),
                StageUpdateMs = Math.Round(r.StageUpdateMs, 2),
                StagePrelateMs = Math.Round(r.StagePrelateMs, 2),
                StagePostlateMs = Math.Round(r.StagePostlateMs, 2),
                StagePresentWaitMs = Math.Round(r.StagePresentWaitMs, 2),
                DrawCalls = r.DrawCalls,
                BotsAlive = r.BotsAlive,
                PhysicsBodies = r.PhysicsBodies,
                GcGen0Delta = r.GcGen0Delta,
                CauseHint = hint
            });
        }
        return list;
    }

    /// <summary>
    /// Stratifies unscoped single-camera frames into draw-call buckets so comparing two
    /// captures with different camera views eliminates view-composition bias.
    /// </summary>
    public static List<CovariateBucketDiffDto> CompareCovariateMatched(
        IReadOnlyList<FrameRow> rowsA,
        IReadOnlyList<FrameRow> rowsB,
        int minBucketFrames = 30)
    {
        var results = new List<CovariateBucketDiffDto>();
        if (rowsA == null || rowsB == null) return results;

        bool hasDrawsA = rowsA.Any(r => r.DrawCalls >= 0);
        bool hasDrawsB = rowsB.Any(r => r.DrawCalls >= 0);
        bool useSetpass = !hasDrawsA || !hasDrawsB;

        (string Label, int Lo, int Hi)[] buckets = useSetpass
            ? new (string, int, int)[]
            {
                ("SetPass 0-300", 0, 300),
                ("SetPass 300-600", 300, 600),
                ("SetPass 600-900", 600, 900),
                ("SetPass 900-1200", 900, 1200),
                ("SetPass 1200-1800", 1200, 1800),
                ("SetPass 1800+", 1800, int.MaxValue)
            }
            : new (string, int, int)[]
            {
                ("0-600", 0, 600),
                ("600-1000", 600, 1000),
                ("1000-1400", 1000, 1400),
                ("1400-1800", 1400, 1800),
                ("1800-2400", 1800, 2400),
                ("2400+", 2400, int.MaxValue)
            };

        foreach (var (label, lo, hi) in buckets)
        {
            var aDt = new List<double>();
            double aDrawSum = 0.0;
            for (int i = 0; i < rowsA.Count; i++)
            {
                var r = rowsA[i];
                if (r.IsSettle != 0 || r.IsScoped > 0 || r.CamCount > 1 || r.DtMs <= 0) continue;
                int metric = useSetpass ? r.Setpass : r.DrawCalls;
                if (metric < 0) continue;
                if (metric >= lo && metric < hi) { aDt.Add(r.DtMs); aDrawSum += metric; }
            }

            var bDt = new List<double>();
            double bDrawSum = 0.0;
            for (int i = 0; i < rowsB.Count; i++)
            {
                var r = rowsB[i];
                if (r.IsSettle != 0 || r.IsScoped > 0 || r.CamCount > 1 || r.DtMs <= 0) continue;
                int metric = useSetpass ? r.Setpass : r.DrawCalls;
                if (metric < 0) continue;
                if (metric >= lo && metric < hi) { bDt.Add(r.DtMs); bDrawSum += metric; }
            }

            if (aDt.Count < minBucketFrames || bDt.Count < minBucketFrames) continue;
            double p50A = Median(aDt);
            double p50B = Median(bDt);
            results.Add(new CovariateBucketDiffDto
            {
                BucketLabel = label,
                CountA = aDt.Count,
                P50DtA = Math.Round(p50A, 3),
                MeanDrawsA = Math.Round(aDrawSum / aDt.Count, 1),
                CountB = bDt.Count,
                P50DtB = Math.Round(p50B, 3),
                MeanDrawsB = Math.Round(bDrawSum / bDt.Count, 1),
                DeltaP50Ms = Math.Round(p50B - p50A, 3),
                Ratio = p50A > 1e-6 ? Math.Round(p50B / p50A, 3) : 0.0
            });
        }
        return results;
    }

    public static void DownsampleChartSeries(
        IReadOnlyList<FrameRow> rows,
        int maxPoints,
        out List<double> timeS,
        out List<double> dtMs,
        out List<double> updateMs,
        out List<double> postlateMs)
    {
        timeS = new List<double>();
        dtMs = new List<double>();
        updateMs = new List<double>();
        postlateMs = new List<double>();
        if (rows == null || rows.Count == 0 || maxPoints <= 0) return;

        int step = Math.Max(1, (rows.Count + maxPoints - 1) / maxPoints);
        for (int i = 0; i < rows.Count; i += step)
        {
            int end = Math.Min(rows.Count, i + step);
            // Preserve the peak dt frame inside each bucket so hitches stay visible on the chart!
            int pick = i;
            for (int j = i + 1; j < end; j++)
            {
                if (rows[j].DtMs > rows[pick].DtMs) pick = j;
            }
            var r = rows[pick];
            timeS.Add(Math.Round(r.TimeS, 2));
            dtMs.Add(Math.Round(r.DtMs, 2));
            updateMs.Add(Math.Round(Math.Max(0.0, r.StageUpdateMs), 2));
            postlateMs.Add(Math.Round(Math.Max(0.0, r.StagePostlateMs), 2));
        }
    }

    private sealed class BinAgg
    {
        public double StartTimeS;
        public int FirstFrame;
        public readonly List<double> Dt = new();
        public readonly List<double> Update = new();
        public readonly List<double> Prelate = new();
        public readonly List<double> Postlate = new();
        public readonly List<double> PresentWait = new();
        public readonly List<double> OtherCams = new();
        public readonly List<double> Draws = new();
        public readonly List<double> Bots = new();
        public readonly List<double> Phys = new();
        public readonly List<double> Clouds = new();
        public int ScopedSum;

        public double MedDt;
        public double? MedUpdate;
        public double? MedPrelate;
        public double? MedPostlate;
        public double? MedPresentWait;
        public double MedOtherCams;
        public double MedDraws;
        public double MedBots;
        public double MedPhys;
        public double MedClouds;
        public double ScopedFrac;

        public void FinalizeMedians()
        {
            MedDt = Median(Dt);
            if (Update.Count > 0) MedUpdate = Median(Update);
            if (Prelate.Count > 0) MedPrelate = Median(Prelate);
            if (Postlate.Count > 0) MedPostlate = Median(Postlate);
            if (PresentWait.Count > 0) MedPresentWait = Median(PresentWait);
            MedOtherCams = Median(OtherCams);
            MedDraws = Median(Draws);
            MedBots = Median(Bots);
            MedPhys = Phys.Count > 0 ? Median(Phys) : 0.0;
            MedClouds = Median(Clouds);
            ScopedFrac = Dt.Count > 0 ? (double)ScopedSum / Dt.Count : 0.0;
        }
    }
}
