using System;
using System.Collections.Generic;
using System.Linq;

namespace OdtTelemetry.Core;

internal enum RaidGcPauseAnomalyState
{
    None,
    TransientExternalWait,
    StuckEnabled
}

internal enum RuntimeGateToggleState
{
    Healthy,
    Unavailable,
    Failed
}

/// <summary>
/// Pure C# (zero-Unity) diagnostic thresholds, anomaly calibration, and classification helpers.
/// Compiled into both ODT-Telemetry (netstandard2.1) and Telemetry.Tests (net10.0) for offline verification.
/// </summary>
internal static class DiagHeuristics
{
    public const int UnityClearedMinMipSentinel = 8;
    public const int AssetBundlesHighInRaidThreshold = 3500;
    public const int AssetBundlesHighOutOfRaidThreshold = 1000;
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
        if (!streamingActive || loadAllMips)
            return false;
        if (desiredMip < blindMipThreshold)
            return false;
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
        if (!streamingActive || !inRaid || isHeadless || isLoading)
            return false;
        // When EngineFixes actively manages a GPU-driven source (ManagedCount > 0), remaining unmanaged
        // textures at Unity's default reduction floor are intentionally cleared distant/half-detail assets.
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
        if (engineFixes1pPinningActive)
            return clampedGlobal;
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
        if (float.IsNaN(nowRt) || float.IsInfinity(nowRt))
            return false;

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

        if (dt < minDtSec)
        {
            return false;
        }

        ratePerSec = (uploadCount - prevUploadCount) / dt;
        prevUploadCount = uploadCount;
        prevSampleAt = nowRt;
        prevSceneKey = normalizedKey;
        return true;
    }

    public static bool IsHighUploadChurn(
        bool streamingActive,
        bool isLoading,
        bool isHeadless,
        double? uploadRatePerSec,
        ulong pendingCount)
    {
        if (!streamingActive || isLoading || isHeadless)
            return false;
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
        if (isLoading || activeSceneLoads > 0)
            return false;

        int maxExpectedBufMb = 64;
        if (eftMipBufferSetting.HasValue && eftMipBufferSetting.Value > maxExpectedBufMb)
        {
            maxExpectedBufMb = eftMipBufferSetting.Value;
        }
        if (streamingActive && engineFixesMipActive && targetUploadBufMb.HasValue && targetUploadBufMb.Value > maxExpectedBufMb)
        {
            maxExpectedBufMb = targetUploadBufMb.Value;
        }

        return uploadBufMb > maxExpectedBufMb;
    }

    public static bool ShouldFlagEngineFixesMipStreamingFailed(
        bool? failed,
        bool? unavailable,
        bool isHeadless)
    {
        return !isHeadless && failed == true && unavailable != true;
    }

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
        if (!streamingActive || !discardUnused)
            return false;
        if (gateFixMipStreaming == true && retainUnusedMips == false)
            return false;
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
        return streamingActive
            && inRaid
            && !isHeadless
            && !isLoading
            && !lockContended
            && treeCount > 0
            && !workerAlive;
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
        if (!streamingActive || isHeadless || !upscalerActive)
            return false;
        if (float.IsNaN(ssRatio) || float.IsInfinity(ssRatio) || ssRatio <= 0.05f || ssRatio >= 0.999f)
            return false;
        if (float.IsNaN(actualBias) || float.IsInfinity(actualBias))
            return false;

        float safeOffset = engineFixesBiasApplied && mainOffset.HasValue && !float.IsNaN(mainOffset.Value) && !float.IsInfinity(mainOffset.Value)
            ? mainOffset.Value
            : 0f;
        float noUpscalerBaseline = expectedQualityBias + safeOffset;
        return actualBias >= noUpscalerBaseline - 0.05f;
    }

    // -------------------------------------------------------------------------
    // Culling: PerfectCulling gating & ScreenDistanceSwitcher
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
        return inRaid
            && !isHeadless
            && samplerExists
            && adaptiveGridReady
            && isUpdating
            && !cellLockContended
            && activeCellNull == true;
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
        return inRaid
            && !isHeadless
            && samplerExists
            && adaptiveGridReady
            && !jobInFlight
            && numOverlapCells > 0
            && snapAllowedCount == 0;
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
        if (!inRaid || isHeadless || !samplerExists || !adaptiveGridReady)
            return false;
        if (float.IsNaN(samplerLodBias) || float.IsInfinity(samplerLodBias)
            || float.IsNaN(qualityLodBias) || float.IsInfinity(qualityLodBias))
        {
            return false;
        }
        return Math.Abs(samplerLodBias - qualityLodBias) > tolerance;
    }

    // -------------------------------------------------------------------------
    // Memory: AssetBundles, DXGI VRAM spillover, RaidGcController, RuntimeGate
    // -------------------------------------------------------------------------

    public static int GetAssetBundlesHighThreshold(bool inRaid)
        => inRaid ? AssetBundlesHighInRaidThreshold : AssetBundlesHighOutOfRaidThreshold;

    public static bool IsAssetBundlesHigh(int loadedCount, bool inRaid)
        => loadedCount >= GetAssetBundlesHighThreshold(inRaid);

    public static bool IsVramSpilloverHigh(double localUsageMb, double localBudgetMb, double nonlocalUsageMb)
    {
        if (double.IsNaN(nonlocalUsageMb) || double.IsInfinity(nonlocalUsageMb))
            return false;
        if (nonlocalUsageMb >= VramSpilloverExtremeNonlocalMb)
            return true;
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
        if (string.IsNullOrWhiteSpace(bundleName))
            return "(unnamed)";

        string trimmed = bundleName.Trim().TrimStart('/', '\\');
        if (trimmed.Length == 0)
            return "(unnamed)";

        int sepIdx = trimmed.IndexOfAny(new[] { '/', '\\' });
        return sepIdx > 0 ? trimmed.Substring(0, sepIdx) : trimmed;
    }

    public static List<(string Prefix, int Count)> SummarizeAssetBundlePrefixes(IEnumerable<string> names, int topN)
    {
        if (names == null || topN <= 0)
            return new List<(string Prefix, int Count)>();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            string prefix = ExtractAssetBundleTopPrefix(name);
            if (counts.TryGetValue(prefix, out int existing))
                counts[prefix] = existing + 1;
            else
                counts[prefix] = 1;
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
            if (isUnavailable == true)
                return RuntimeGateToggleState.Unavailable;
            if (isFailed == true)
                return RuntimeGateToggleState.Failed;
            return RuntimeGateToggleState.Healthy;
        }

        if (isFailed == true)
        {
            return legacyFailureHeuristic
                ? RuntimeGateToggleState.Failed
                : RuntimeGateToggleState.Unavailable;
        }

        return RuntimeGateToggleState.Healthy;
    }
}
