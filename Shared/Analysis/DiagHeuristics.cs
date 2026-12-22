using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace OdtTelemetry.Shared.Analysis;

public enum RaidGcPauseAnomalyState
{
    None,
    TransientExternalWait,
    StuckEnabled
}

public enum RuntimeGateToggleState
{
    Healthy,
    Unavailable,
    Failed
}

public struct MipUploadRingSample
{
    public float RealtimeSec;
    public ulong UploadCount;
    public string SceneKey;
    public bool IsLoading;
}

public sealed class DuplicateRenderTextureGroup
{
    public string Name { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Count { get; set; }
    public double TotalMb { get; set; }
}

/// <summary>
/// Pure C# (zero-Unity, netstandard2.1 + net10.0) diagnostic thresholds, anomaly calibration,
/// and universal runtime invariant classifiers shared between ODT-Telemetry.dll and telem.exe.
/// </summary>
public static class DiagHeuristics
{
    public const int UnityClearedMinMipSentinel = 8;
    public const int AssetBundlesHighInRaidThreshold = 3500;
    public const int AssetBundlesHighOutOfRaidThreshold = 1000;
    public const int ObjectsFactoryStaleCrossRaidThreshold = 150;
    public const double VramSpilloverLocalPressureFraction = 0.85;
    public const double VramSpilloverLocalPressureNonlocalMb = 1024.0;
    public const double VramSpilloverExtremeNonlocalMb = 4096.0;
    public const double MinUploadRateWindowSec = 0.25;
    public const double MaxUploadRateWindowSec = 30.0;
    public const double HighUploadChurnRatePerSec = 60.0;
    public const ulong HighUploadChurnPendingCount = 128UL;
    public const double DesiredExceedsBudgetRatio = 1.35;
    public const double DesiredExceedsBudgetMarginMb = 512.0;
    public const double DesiredExceedsCurrentMarginMb = 128.0;
    public const float DefaultPerfectCullingLodBiasTolerance = 0.05f;
    public const int DefaultMaxExternalEnabledChecks = 2;
    public const float UnseenPlaceYThreshold = -5000f;
    public const float StretchedJointDistThresholdM = 5.0f;
    public const float PooledSpringJointDistThresholdM = 100.0f;
    public const float ExtremeAngularVelocityThreshold = 20.0f;
    public const double GpuClockDriftWarnMhz = 30.0;

    private static readonly HashSet<string> AllowedMultiInstanceRtNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "(unnamed)",
        "ShadowMap",
        "CameraTarget",
        "TempBuffer",
        "UnityInternal",
        "Cubemap",
        "ReflectionProbe",
        "BakedProbe"
    };

    private static readonly Regex CoroutineMoveNextRx = new(
        @"([A-Za-z0-9_.`+]+(?:\+<[^>]+>d__\d+|\.<[^>]+>d__\d+)\.MoveNext)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex BenignObjectPoolBoneRx = new(
        @"bone\s+mod_[^\r\n]+\s+not\s+found\s+in\s+GameObject",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // -------------------------------------------------------------------------
    // MipStreaming: quality bias, GPU-driven, 1P weapon, upload rate, budget
    // -------------------------------------------------------------------------

    public static int ComputeExpectedQualityBias(int? eftTexQuality, bool sdMode)
    {
        int quality = eftTexQuality ?? 2;
        int raw = 2 - quality + (sdMode ? 1 : 0);
        if (raw < 0) return 0;
        if (raw > 2) return 2;
        return raw;
    }

    public static int ComputeGpuDrivenBlindMipThreshold(
        int expectedQualityBias,
        int globalMipLimit,
        bool isLowHeadroom)
    {
        int clampedQuality = expectedQualityBias < 0 ? 0 : (expectedQualityBias > 2 ? 2 : expectedQualityBias);
        int clampedGlobal = globalMipLimit > 0 ? globalMipLimit : 0;
        int baseBias = clampedQuality >= clampedGlobal ? clampedQuality : clampedGlobal;
        int baseThreshold = baseBias + 1;
        if (baseThreshold < 2) baseThreshold = 2;
        return baseThreshold + (isLowHeadroom ? 1 : 0);
    }

    public static bool IsTextureManagedByExplicitMip(
        int requestedMip,
        int minMip,
        out bool byRequested,
        out bool byMinMip)
    {
        byRequested = requestedMip >= 0;
        byMinMip = minMip >= 0 && minMip < UnityClearedMinMipSentinel;
        return byRequested || byMinMip;
    }

    public static bool IsGpuDrivenTextureBlind(
        bool streamingActive,
        int desiredMip,
        int requestedMip,
        int minMip,
        bool loadAllMips,
        int blindMipThreshold)
    {
        if (!streamingActive || loadAllMips) return false;
        if (desiredMip < blindMipThreshold) return false;
        return requestedMip < 0 && (minMip < 0 || minMip >= UnityClearedMinMipSentinel);
    }

    public static bool ShouldFlagGpuDrivenStreamingBlind(
        bool streamingActive,
        bool inRaid,
        bool isHeadless,
        bool isLoading,
        int gpuiExclusiveBlind,
        int impostorsExclusiveBlind,
        int windowsExclusiveBlind,
        bool engineFixesMipActive = false,
        int gpuiManagedCount = 0,
        int impostorsManagedCount = 0,
        int windowsManagedCount = 0)
    {
        if (!streamingActive || !inRaid || isHeadless || isLoading) return false;
        bool gpuiBlind = gpuiExclusiveBlind > 0 && (!engineFixesMipActive || gpuiManagedCount == 0);
        bool impBlind = impostorsExclusiveBlind > 0 && (!engineFixesMipActive || impostorsManagedCount == 0);
        bool winBlind = windowsExclusiveBlind > 0 && (!engineFixesMipActive || windowsManagedCount == 0);
        return gpuiBlind || impBlind || winBlind;
    }

    public static int ComputeFirstPersonMaxExpectedMip(
        bool engineFixes1pPinningActive,
        int globalMipLimit,
        int expectedQualityBias)
    {
        int clampedGlobal = globalMipLimit > 0 ? globalMipLimit : 0;
        if (engineFixes1pPinningActive) return clampedGlobal;
        int clampedQuality = expectedQualityBias < 0 ? 0 : (expectedQualityBias > 2 ? 2 : expectedQualityBias);
        return clampedGlobal >= clampedQuality ? clampedGlobal : clampedQuality;
    }

    public static bool IsFirstPersonTextureBlurred(
        bool streamingActive,
        bool isStream,
        int loadedMip,
        int expectedMaxMip)
    {
        return streamingActive && isStream && loadedMip > expectedMaxMip;
    }

    public static bool ShouldFlagFirstPersonWeaponBlurred(
        bool streamingActive,
        bool inRaid,
        bool inHideout,
        bool isHeadless,
        bool isLoading,
        bool playerAlive,
        bool isFirstPerson,
        int blurredCount)
    {
        return streamingActive
            && inRaid
            && !inHideout
            && !isHeadless
            && !isLoading
            && playerAlive
            && isFirstPerson
            && blurredCount > 0;
    }

    public static bool IsDesiredSignificantlyExceedingBudget(
        bool streamingActive,
        double desiredMb,
        double currentMb,
        double budgetMb)
    {
        if (!streamingActive
            || double.IsNaN(desiredMb) || double.IsInfinity(desiredMb)
            || double.IsNaN(currentMb) || double.IsInfinity(currentMb)
            || double.IsNaN(budgetMb) || double.IsInfinity(budgetMb)
            || budgetMb <= 0.0)
        {
            return false;
        }

        bool exceedsRatioOrMargin = desiredMb > budgetMb * DesiredExceedsBudgetRatio
            || (desiredMb - budgetMb) > DesiredExceedsBudgetMarginMb;
        bool unmetDemand = desiredMb > currentMb + DesiredExceedsCurrentMarginMb;
        return exceedsRatioOrMargin && unmetDemand;
    }

    public static bool TryComputeBoundedUploadRate(
        ulong uploadCount,
        float nowRt,
        string sceneKey,
        bool isLoading,
        ref ulong prevUploadCount,
        ref float prevSampleAt,
        ref string prevSceneKey,
        out double ratePerSec,
        double minDtSec = MinUploadRateWindowSec,
        double maxDtSec = MaxUploadRateWindowSec)
    {
        ratePerSec = 0.0;
        if (float.IsNaN(nowRt) || float.IsInfinity(nowRt)) return false;

        string normalizedKey = sceneKey ?? string.Empty;
        if (isLoading)
        {
            prevUploadCount = uploadCount;
            prevSampleAt = -1f;
            prevSceneKey = normalizedKey;
            return false;
        }

        if (prevSampleAt < 0f || !string.Equals(prevSceneKey, normalizedKey, StringComparison.Ordinal))
        {
            prevUploadCount = uploadCount;
            prevSampleAt = nowRt;
            prevSceneKey = normalizedKey;
            return false;
        }

        double dt = nowRt - prevSampleAt;
        if (dt < 0.0 || dt > maxDtSec || uploadCount < prevUploadCount)
        {
            prevUploadCount = uploadCount;
            prevSampleAt = nowRt;
            prevSceneKey = normalizedKey;
            return false;
        }

        if (dt < minDtSec) return false;

        ratePerSec = (uploadCount - prevUploadCount) / dt;
        prevUploadCount = uploadCount;
        prevSampleAt = nowRt;
        prevSceneKey = normalizedKey;
        return true;
    }

    public static bool TryComputeRollingUploadRate(
        IReadOnlyList<MipUploadRingSample> samplesOrderedChronologically,
        float nowRt,
        string activeSceneKey,
        double windowSec,
        out double ratePerSec,
        out ulong uploadDelta,
        double minSpanSec = 2.0)
    {
        ratePerSec = 0.0;
        uploadDelta = 0UL;
        if (samplesOrderedChronologically == null || samplesOrderedChronologically.Count < 2)
            return false;
        if (float.IsNaN(nowRt) || float.IsInfinity(nowRt) || windowSec <= 0.0)
            return false;

        string scene = activeSceneKey ?? string.Empty;
        double cutoff = nowRt - windowSec;
        int latestIdx = samplesOrderedChronologically.Count - 1;
        var latest = samplesOrderedChronologically[latestIdx];
        if (latest.IsLoading) return false;
        if (!string.Equals(latest.SceneKey ?? string.Empty, scene, StringComparison.Ordinal))
            return false;

        int earliestIdx = latestIdx;
        for (int i = latestIdx - 1; i >= 0; i--)
        {
            var s = samplesOrderedChronologically[i];
            if (s.IsLoading) break;
            if (!string.Equals(s.SceneKey ?? string.Empty, scene, StringComparison.Ordinal)) break;
            if (s.RealtimeSec > latest.RealtimeSec || s.UploadCount > latest.UploadCount) break;
            if (s.RealtimeSec < cutoff)
            {
                if (earliestIdx == latestIdx) earliestIdx = i;
                break;
            }
            earliestIdx = i;
        }

        if (earliestIdx == latestIdx) return false;
        var earliest = samplesOrderedChronologically[earliestIdx];
        double dt = latest.RealtimeSec - earliest.RealtimeSec;
        if (dt < minSpanSec || latest.UploadCount < earliest.UploadCount) return false;

        uploadDelta = latest.UploadCount - earliest.UploadCount;
        ratePerSec = uploadDelta / dt;
        return true;
    }

    public static bool IsHighUploadChurn(
        bool streamingActive,
        bool isLoading,
        bool isHeadless,
        double? uploadRatePerSec,
        ulong pendingCount)
    {
        if (!streamingActive || isLoading || isHeadless) return false;
        if (uploadRatePerSec.HasValue && !double.IsNaN(uploadRatePerSec.Value) && uploadRatePerSec.Value >= HighUploadChurnRatePerSec)
            return true;
        return pendingCount >= HighUploadChurnPendingCount;
    }

    public static bool IsUploadBufferLeaked(
        bool streamingActive,
        bool isLoading,
        int uploadBufMb,
        int activeSceneLoads,
        bool engineFixesMipActive,
        int? targetUploadBufMb,
        int? eftMipBufferSetting)
    {
        if (isLoading || activeSceneLoads > 0) return false;

        int maxExpectedBufMb = 64;
        if (eftMipBufferSetting.HasValue && eftMipBufferSetting.Value > maxExpectedBufMb)
            maxExpectedBufMb = eftMipBufferSetting.Value;
        if (streamingActive && engineFixesMipActive && targetUploadBufMb.HasValue && targetUploadBufMb.Value > maxExpectedBufMb)
            maxExpectedBufMb = targetUploadBufMb.Value;

        return uploadBufMb > maxExpectedBufMb;
    }

    public static bool ShouldFlagEngineFixesMipStreamingFailed(bool? failed, bool? unavailable, bool isHeadless)
        => !isHeadless && failed == true && unavailable != true;

    public static bool ShouldFlagNativeDistSqPatchInactive(
        bool streamingActive,
        bool isHeadless,
        bool? gateFixMipStreaming,
        bool? enableNativePatches,
        bool? unavailable,
        bool? nativeActive,
        bool? fastUnityMipStreaming = null)
    {
        return streamingActive
            && !isHeadless
            && gateFixMipStreaming == true
            && enableNativePatches == true
            && fastUnityMipStreaming != false
            && unavailable != true
            && nativeActive != true;
    }

    public static bool ShouldFlagDiscardUnusedMipsOn(
        bool streamingActive,
        bool discardUnused,
        bool? gateFixMipStreaming,
        bool? retainUnusedMips)
    {
        if (!streamingActive || !discardUnused) return false;
        if (gateFixMipStreaming == true && retainUnusedMips == false) return false;
        return true;
    }

    public static bool ShouldFlagQuadTreeWorkerDead(
        bool streamingActive,
        bool inRaid,
        bool isHeadless,
        bool isLoading,
        bool lockContended,
        int treeCount,
        bool workerAlive)
    {
        return streamingActive && inRaid && !isHeadless && !isLoading && !lockContended && treeCount > 0 && !workerAlive;
    }

    public static bool IsOpticCameraOverbiased(
        bool streamingActive,
        bool isHeadless,
        float actualBias,
        int expectedQualityBias,
        bool engineFixesBiasApplied,
        float? opticOffset)
    {
        if (!streamingActive || isHeadless || float.IsNaN(actualBias) || float.IsInfinity(actualBias))
            return false;

        float safeOffset = engineFixesBiasApplied && opticOffset.HasValue && !float.IsNaN(opticOffset.Value) && !float.IsInfinity(opticOffset.Value)
            ? opticOffset.Value
            : 0f;
        float expectedOpticThreshold = expectedQualityBias + safeOffset - 0.5f;
        float threshold = Math.Min(-0.5f, expectedOpticThreshold);
        return actualBias < threshold;
    }

    public static bool IsMainCameraUpscalerBiasMissing(
        bool streamingActive,
        bool isHeadless,
        bool upscalerActive,
        float ssRatio,
        float actualBias,
        int expectedQualityBias,
        bool engineFixesBiasApplied,
        float? mainOffset)
    {
        if (!streamingActive || isHeadless || !upscalerActive) return false;
        if (float.IsNaN(ssRatio) || float.IsInfinity(ssRatio) || ssRatio <= 0.05f || ssRatio >= 0.999f) return false;
        if (float.IsNaN(actualBias) || float.IsInfinity(actualBias)) return false;

        float safeOffset = engineFixesBiasApplied && mainOffset.HasValue && !float.IsNaN(mainOffset.Value) && !float.IsInfinity(mainOffset.Value)
            ? mainOffset.Value
            : 0f;
        float noUpscalerBaseline = expectedQualityBias + safeOffset;
        return actualBias >= noUpscalerBaseline - 0.05f;
    }

    // -------------------------------------------------------------------------
    // Culling
    // -------------------------------------------------------------------------

    public static bool ShouldFlagPerfectCullingActiveCellNull(
        bool inRaid,
        bool isHeadless,
        bool samplerExists,
        bool adaptiveGridReady,
        bool isUpdating,
        bool cellLockContended,
        bool? activeCellNull)
    {
        return inRaid && !isHeadless && samplerExists && adaptiveGridReady && isUpdating && !cellLockContended && activeCellNull == true;
    }

    public static bool ShouldFlagPerfectCullingAllSnapRaysBlocked(
        bool inRaid,
        bool isHeadless,
        bool samplerExists,
        bool adaptiveGridReady,
        bool jobInFlight,
        int numOverlapCells,
        int? snapAllowedCount)
    {
        return inRaid && !isHeadless && samplerExists && adaptiveGridReady && !jobInFlight && numOverlapCells > 0 && snapAllowedCount == 0;
    }

    public static bool ShouldFlagPerfectCullingLodBiasDesync(
        bool inRaid,
        bool isHeadless,
        bool samplerExists,
        bool adaptiveGridReady,
        float samplerLodBias,
        float qualityLodBias,
        float tolerance = DefaultPerfectCullingLodBiasTolerance)
    {
        if (!inRaid || isHeadless || !samplerExists || !adaptiveGridReady) return false;
        if (float.IsNaN(samplerLodBias) || float.IsInfinity(samplerLodBias)
            || float.IsNaN(qualityLodBias) || float.IsInfinity(qualityLodBias))
        {
            return false;
        }
        return Math.Abs(samplerLodBias - qualityLodBias) > tolerance;
    }

    // -------------------------------------------------------------------------
    // Memory, Pools, RenderTextures, Physics, Ragdolls, Singletons, Coroutines
    // -------------------------------------------------------------------------

    public static int GetAssetBundlesHighThreshold(bool inRaid)
        => inRaid ? AssetBundlesHighInRaidThreshold : AssetBundlesHighOutOfRaidThreshold;

    public static bool IsAssetBundlesHigh(int loadedCount, bool inRaid)
        => loadedCount >= GetAssetBundlesHighThreshold(inRaid);

    public static bool IsObjectsFactoryZombiePoolsPresent(int zombieTotal, bool isLoading)
        => !isLoading && zombieTotal > 0;

    public static bool IsObjectsFactoryStaleCrossRaidHigh(bool inRaid, int currentRaidNum, int staleCrossRaidTotal)
        => inRaid && currentRaidNum >= 2 && staleCrossRaidTotal >= ObjectsFactoryStaleCrossRaidThreshold;

    public static bool IsPlayerZombiePoolLeaked(bool inRaid, bool isLoading, bool playerZombiePoolAlive)
        => !inRaid && !isLoading && playerZombiePoolAlive;

    public static List<DuplicateRenderTextureGroup> DetectDuplicateRenderTextures(
        IEnumerable<(string Name, int Width, int Height, bool Created, long Bytes)> rts,
        int minDuplicateCount = 3,
        double minGroupMb = 48.0)
    {
        var result = new List<DuplicateRenderTextureGroup>();
        if (rts == null) return result;

        var groups = new Dictionary<(string Name, int W, int H), (int Count, long Bytes)>();
        foreach (var rt in rts)
        {
            if (!rt.Created) continue;
            string name = (rt.Name ?? string.Empty).Trim();
            if (name.Length == 0 || AllowedMultiInstanceRtNames.Contains(name)) continue;

            var key = (name, rt.Width, rt.Height);
            if (groups.TryGetValue(key, out var cur))
                groups[key] = (cur.Count + 1, cur.Bytes + Math.Max(0L, rt.Bytes));
            else
                groups[key] = (1, Math.Max(0L, rt.Bytes));
        }

        foreach (var kv in groups)
        {
            double mb = kv.Value.Bytes / (1024.0 * 1024.0);
            if (kv.Value.Count >= minDuplicateCount && mb >= minGroupMb)
            {
                result.Add(new DuplicateRenderTextureGroup
                {
                    Name = kv.Key.Name,
                    Width = kv.Key.W,
                    Height = kv.Key.H,
                    Count = kv.Value.Count,
                    TotalMb = Math.Round(mb, 2)
                });
            }
        }

        result.Sort((a, b) => b.TotalMb.CompareTo(a.TotalMb));
        return result;
    }

    public static bool IsPhysicsSimulateIdleLeak(bool inRaid, bool canRunSimulate, int registeredBodies, int activeRagdolls)
        => inRaid && canRunSimulate && registeredBodies > 0 && activeRagdolls == 0;

    public static bool IsPooledPrefabLivePhysics(float posY, float? springJointSpanM)
        => posY <= UnseenPlaceYThreshold || (springJointSpanM.HasValue && springJointSpanM.Value > PooledSpringJointDistThresholdM);

    public static bool IsSpinningRagdollOrFloatingWeapon(
        float? weaponRbPosY,
        float? weaponToPelvisDistM,
        float maxAngularVel)
    {
        if (weaponRbPosY.HasValue && weaponRbPosY.Value <= UnseenPlaceYThreshold) return true;
        if (weaponToPelvisDistM.HasValue && weaponToPelvisDistM.Value > StretchedJointDistThresholdM) return true;
        return maxAngularVel > ExtremeAngularVelocityThreshold;
    }

    public static bool IsSainVisionCoroutineDead(
        int totalSainBots,
        int frozenHeadpointCount,
        int zeroHeadpointCount,
        int losButBlindCount)
    {
        if (totalSainBots < 3) return false;
        int broken = Math.Max(frozenHeadpointCount, zeroHeadpointCount);
        if (broken >= 3 && losButBlindCount > 0) return true;
        return broken >= Math.Max(3, totalSainBots / 2);
    }

    public static bool IsZombieEnvironmentTriggerGroup(bool hasInstance, bool haveRoot, bool rootTriggerDestroyedOrNull)
        => hasInstance && haveRoot && rootTriggerDestroyedOrNull;

    public static bool IsVramSpilloverHigh(double localUsageMb, double localBudgetMb, double nonlocalUsageMb)
    {
        if (double.IsNaN(nonlocalUsageMb) || double.IsInfinity(nonlocalUsageMb)) return false;
        if (nonlocalUsageMb >= VramSpilloverExtremeNonlocalMb) return true;
        if (double.IsNaN(localUsageMb) || double.IsInfinity(localUsageMb)
            || double.IsNaN(localBudgetMb) || double.IsInfinity(localBudgetMb)
            || localBudgetMb <= 0.0)
        {
            return false;
        }
        return localUsageMb >= localBudgetMb * VramSpilloverLocalPressureFraction
            && nonlocalUsageMb >= VramSpilloverLocalPressureNonlocalMb;
    }

    public static string ExtractAssetBundleTopPrefix(string bundleName)
    {
        if (string.IsNullOrWhiteSpace(bundleName)) return "(unnamed)";
        string trimmed = bundleName.Trim().TrimStart('/', '\\');
        if (trimmed.Length == 0) return "(unnamed)";
        int sepIdx = trimmed.IndexOfAny(new[] { '/', '\\' });
        return sepIdx > 0 ? trimmed.Substring(0, sepIdx) : trimmed;
    }

    public static List<(string Prefix, int Count)> SummarizeAssetBundlePrefixes(IEnumerable<string> names, int topN)
    {
        if (names == null || topN <= 0) return new List<(string Prefix, int Count)>();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            string prefix = ExtractAssetBundleTopPrefix(name);
            counts[prefix] = counts.TryGetValue(prefix, out int existing) ? existing + 1 : 1;
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(topN)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    public static RaidGcPauseAnomalyState EvaluateRaidGcPauseState(
        bool inRaid,
        bool? pauseRaidGcSetting,
        bool? wePausedGc,
        bool gcModeIsEnabled,
        bool? hasSufficientRam,
        int? externalEnabledUnchangedChecks,
        int maxExternalEnabledChecks = DefaultMaxExternalEnabledChecks)
    {
        if (!inRaid || pauseRaidGcSetting != true || wePausedGc != true || !gcModeIsEnabled)
            return RaidGcPauseAnomalyState.None;
        if (hasSufficientRam == false)
            return RaidGcPauseAnomalyState.None;

        int limit = maxExternalEnabledChecks > 0 ? maxExternalEnabledChecks : DefaultMaxExternalEnabledChecks;
        if (externalEnabledUnchangedChecks.HasValue && externalEnabledUnchangedChecks.Value < limit)
            return RaidGcPauseAnomalyState.TransientExternalWait;

        return RaidGcPauseAnomalyState.StuckEnabled;
    }

    public static RuntimeGateToggleState ClassifyRuntimeGateToggle(
        bool? isFailed,
        bool? isUnavailable,
        bool hasExplicitUnavailableApi,
        bool legacyFailureHeuristic)
    {
        if (hasExplicitUnavailableApi)
        {
            if (isUnavailable == true) return RuntimeGateToggleState.Unavailable;
            if (isFailed == true) return RuntimeGateToggleState.Failed;
            return RuntimeGateToggleState.Healthy;
        }

        if (isFailed == true)
            return legacyFailureHeuristic ? RuntimeGateToggleState.Failed : RuntimeGateToggleState.Unavailable;

        return RuntimeGateToggleState.Healthy;
    }

    // -------------------------------------------------------------------------
    // Error, Coroutine, GPU Clock & Subsystem Classification
    // -------------------------------------------------------------------------

    public static bool IsBenignErrorNoise(string source, string message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        return BenignObjectPoolBoneRx.IsMatch(message);
    }

    public static bool IsCoroutineKillStack(string stackTrace, out string coroutineMethod)
    {
        coroutineMethod = string.Empty;
        if (string.IsNullOrEmpty(stackTrace)) return false;
        bool hasSetupCoroutine = stackTrace.IndexOf("UnityEngine.SetupCoroutine.InvokeMoveNext", StringComparison.Ordinal) >= 0
            || stackTrace.IndexOf("SetupCoroutine:InvokeMoveNext", StringComparison.Ordinal) >= 0;
        if (!hasSetupCoroutine) return false;

        var m = CoroutineMoveNextRx.Match(stackTrace);
        if (m.Success)
            coroutineMethod = m.Groups[1].Value;
        else
            coroutineMethod = "UnityEngine.SetupCoroutine.InvokeMoveNext";
        return true;
    }

    public static bool IsGpuClockDrift(double baseClockMhz, double testClockMhz, out double deltaMhz)
    {
        deltaMhz = testClockMhz - baseClockMhz;
        if (baseClockMhz <= 0.0 || testClockMhz <= 0.0) return false;
        return Math.Abs(deltaMhz) >= GpuClockDriftWarnMhz;
    }

    public static string ClassifyHarmonySubsystem(string declaringTypeFullName, string methodName)
    {
        string combined = $"{declaringTypeFullName ?? string.Empty}.{methodName ?? string.Empty}";
        // Specific high-priority systems first
        if (ContainsAny(combined, "Corpse", "Ragdoll", "OnDead", "Kill", "Death")) return "Ragdoll / Corpse / Death";
        if (ContainsAny(combined, "BotOwner", "BotsController", "BotsGroup", "BotBrain", "BotAgent", "BotWeapon", "BotMover", "BotAim", "BotReload", "BotDoor", "BotZone", "BotSpawner", "BotMemory", "BotGroup", "BotDifficulty", "LookSensor", "SAIN", "BigBrain", "ORBIT", "AICore", "NavMesh", "EnemyVision", "EnemyInfo", "Boss")) return "Bot AI / Vision / Aim";
        if (ContainsAny(combined, "Camera", "Shadow", "PostProcess", "SSAA", "DLSS", "HBAO", "GTAO", "NRD", "Prism", "Light", "Weather", "TOD_", "Volumetric", "CommandBuffer", "OnRenderImage", "Optic", "BloodOnScreen", "NVG", "Thermal")) return "Camera / Shaders / Shadows";
        if (ContainsAny(combined, "Culling", "LODGroup", "GPUInstancer", "ScreenDistanceSwitcher", "Occlusion")) return "Culling / LOD";
        if (ContainsAny(combined, "Mip", "Texture", "RenderTexture", "Shader", "Material")) return "Textures / MipStreaming";
        if (ContainsAny(combined, "Audio", "Sound", "BetterAudio", "SpatialAudio", "FMOD", "Acoustic")) return "Audio";
        if (ContainsAny(combined, "Physics", "Rigidbody", "Collider", "Joint", "Cloth", "Tripwire", "BTR")) return "Physics / Colliders";
        if (ContainsAny(combined, "Hideout", "AreaData", "ProductionController", "GeneratorBehaviour")) return "Hideout";
        if (ContainsAny(combined, "Canvas", "RectTransform", "Layout", "EFT.UI", ".UI.", "ScreenManager", "InventoryScreen", "TradingScreen", "MenuTaskBar", "Tooltip", "GridView")) return "UI / Menus";
        if (ContainsAny(combined, "InventoryLogic", "HandBook", "WishlistManager", "Trader", "RagFair", "Flea", "LootItem", "Lootable", "Stash", "ItemFactory", "CompoundItem", "Slot", "StackSlot", "SearchableItem", "Container", "MagazineItem", "AmmoTemplate")) return "Inventory / Items / Traders";
        if (ContainsAny(combined, "HealthSystem", "HealthController", "DamageInfo", "Stamina", "Physical", "Bleeding", "Fracture", "Pain", "Concussion", "MedKit", "ActiveHealth")) return "Health / Damage / Stamina";
        if (ContainsAny(combined, "Quest", "Profile", "Skill", "Achievement", "Prestige", "TaskCondition")) return "Quests / Profile / Skills";
        if (ContainsAny(combined, "EFT.Interactive", "WorldInteractiveObject", "Door", "Exfiltration", "InteractionContext", "Airdrop", "Keycard", "Lockable", "Switch", "LampController")) return "World / Doors / Exfils / Airdrops";
        if (ContainsAny(combined, "ObjectsFactory", "AssetPool", "AssetBundle", "EasyAssets", "DependencyGraph", "GarbageCollector", "UnloadUnusedAssets", "Resources", "SceneManager", "AssetsManager", "GameWorld", "TarkovApplication", "AbstractGame", "LocalGame", "LoadScenes", "ScenesPreset", "PoolManager")) return "Raid Lifecycle / Pools / Loading";
        if (ContainsAny(combined, "HandsController", "FirearmController", "MedsController", "WeaponPrefab", "EFT.Player", "Player.", "MovementContext", "ProceduralWeaponAnimation", "EFT.Animations", "FirearmsAnimator", "WeaponMounting", "Vaulting", "EFT.Firearms", "Ballistics", "Bullet", "Recoil", "Hands")) return "Player / Hands / Weapons";
        if (ContainsAny(combined, "RequestHandler", "Backend", "Session", "Network", "Fika", "ObservedPlayer", "Synchronizable")) return "Backend / Network / Sync";
        if (ContainsAny(combined, "Input", "KeyCode", "Hotkey", "Translator", "GamePlayerOwner", "TranslateCommand")) return "Input / Controls";
        if (ContainsAny(combined, "EFT.Settings", "PlayerPrefs", "SharedGameSettings")) return "Settings / Config";
        return "Other";
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.IndexOf(needles[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    public static bool IsLoadingOrPreRaidScreen(string screenType)
    {
        if (string.IsNullOrWhiteSpace(screenType)) return false;
        string s = screenType.Trim();
        return s.Equals("TimeHasCome", StringComparison.OrdinalIgnoreCase)
            || s.Equals("FinalCountdown", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("MatchMaker", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Loading", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNonGameplayHangContext(string context, string screenType)
    {
        if (IsLoadingOrPreRaidScreen(screenType))
            return true;

        if (string.IsNullOrWhiteSpace(context))
            return false;

        string ctx = context.Trim();
        return ctx.Equals("raid_loading", StringComparison.OrdinalIgnoreCase)
            || ctx.Equals("menu_transition", StringComparison.OrdinalIgnoreCase)
            || ctx.Equals("menu", StringComparison.OrdinalIgnoreCase);
    }
}
