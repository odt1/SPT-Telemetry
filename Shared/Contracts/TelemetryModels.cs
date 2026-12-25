using System;
using System.Collections.Generic;

namespace OdtTelemetry.Shared.Contracts;

public static class TelemetrySchema
{
    public const int CurrentVersion = 2;
    public const int FramesColumnsV1 = 66;
    public const int FramesColumnsV2 = 70;
}

public static class FindingSeverity
{
    public const string Critical = "CRITICAL";
    public const string High = "HIGH";
    public const string Medium = "MEDIUM";
    public const string Low = "LOW";
    public const string Info = "INFO";

    public static int Rank(string severity) => (severity ?? string.Empty).ToUpperInvariant() switch
    {
        Critical => 0,
        High => 1,
        Medium => 2,
        Low => 3,
        _ => 4
    };
}

public sealed class Finding
{
    public string Id { get; set; } = string.Empty;
    public string Severity { get; set; } = FindingSeverity.Info;
    public string Category { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Recommendation { get; set; } = string.Empty;
    public Dictionary<string, string> Evidence { get; set; }
}

public struct FrameRow
{
    public long QpcTicks;
    public int Frame;
    public double TimeS;
    public int PhaseIdx;
    public int IsSettle;
    public double DtMs;
    public double MainThreadMs;

    public int DrawCalls;
    public int Setpass;
    public int ShadowCasters;
    public int Batches;
    public int SkinnedMeshes;

    public int CamCount;
    public double MainTotalMs;
    public double MainCullMs;
    public double MainDrawMs;
    public double OpticTotalMs;
    public double OpticCullMs;
    public double OpticDrawMs;
    public double OtherCamsMs;

    public double StageEarlyMs;
    public double StageFixedMs;
    public double StageUpdateMs;
    public double StagePrelateMs;
    public double StagePostlateMs;

    public int GcGen0Delta;
    public double MonoHeapMb;
    public int GcMode;
    public int IsScoped;
    public double CamTurnDeg;
    public double PosX;
    public double PosY;
    public double PosZ;
    public double Yaw;
    public double Pitch;

    public double SunAlt;
    public double Clouds;
    public double Fog;
    public double Rain;
    public double SunIntensity;
    public int SunShadows;
    public int ShadowCascades;
    public double ShadowDist;
    public double LodBias;
    public int Indoor;

    public int BotsAlive;
    public int BotsActive;
    public int BotsCombat;
    public int BotsVisible;
    public int Bots30m;
    public int Bots80m;
    public int BotsLoading;
    public int BotsDelayed;
    public int RagdollsActive;
    public int AnimatorsActive;

    public int SmoothieLodSkipped;
    public int DistantShadowRem;

    public double RenderThreadMs;
    public double StagePresentWaitMs;
    public double VramLocalMb;
    public double VramNonlocalMb;
    public double VramBudgetMb;
    public int GpuUtilPct;
    public int GpuClockMhz;
    public int GpuTempC;
    public ulong GpuThrottleMask;

    // v2 additive 2 Hz scalars (default -1 / 0 on legacy 56/57/66-col captures)
    public int PhysicsBodies;
    public int PhysicsSimActive;
    public int BotsDormant;
    public int FirstChanceExcRate;
}

public sealed class SessionHeartbeatRow
{
    public string Utc { get; set; } = string.Empty;
    public long QpcTicks { get; set; }
    public double UptimeS { get; set; }
    public string Map { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public double FpsP50 { get; set; }
    public double FpsP95 { get; set; }
    public double RamPrivateMb { get; set; }
    public double MonoUsedMb { get; set; }
    public double VramLocalMb { get; set; }
    public double VramNonlocalMb { get; set; }
    public int AssetBundles { get; set; }
    public int ObjectsFactoryPools { get; set; }
    public ulong MipUploadsTotal { get; set; }
    public int BotsAlive { get; set; }
    public int PhysicsBodies { get; set; }
    public long ErrorsRealTotal { get; set; }
    // v3 SPT 5.0 additive columns (-1 on legacy SPT 4.1 17-column heartbeat CSVs)
#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonPropertyName("coreclr_heap_mb")]
#endif
    public double CoreClrHeapMb { get; set; } = -1.0;
#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonPropertyName("il2cpp_pool_live")]
#endif
    public int Il2CppPoolLive { get; set; } = -1;
}

public sealed class TimelineEvent
{
    public long QpcTicks { get; set; }
    public int Frame { get; set; }
    public double? TimeS { get; set; }
    public string Utc { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}

public sealed class SessionHistoryEntry
{
    public string SessionId { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string Utc { get; set; } = string.Empty;
    public bool CleanExit { get; set; }
    public string EftVersion { get; set; } = string.Empty;
    public string SptVersion { get; set; } = string.Empty;
    public double? FpsP50 { get; set; }
    public long RealErrorsCount { get; set; }
    public Dictionary<string, string> ModVersions { get; set; } = new();
    public Dictionary<string, string> ConfigHashes { get; set; } = new();
}

public sealed class SessionDeltaSummary
{
    public string BaselineSessionId { get; set; } = string.Empty;
    public string BaselineUtc { get; set; } = string.Empty;
    public bool BaselineWasClean { get; set; }
    public List<string> AddedMods { get; set; } = new();
    public List<string> RemovedMods { get; set; } = new();
    public List<string> UpdatedMods { get; set; } = new();
    public List<string> ChangedConfigFiles { get; set; } = new();

#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonIgnore]
#endif
    public bool HasChanges =>
        AddedMods.Count > 0 || RemovedMods.Count > 0 || UpdatedMods.Count > 0 || ChangedConfigFiles.Count > 0;
}

public sealed class SystemSummaryDto
{
    public string CapturedUtc { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public string Map { get; set; } = string.Empty;
    public bool InRaid { get; set; }
    public bool IsHeadless { get; set; }
    public string EftVersion { get; set; } = string.Empty;
    public string UnityVersion { get; set; } = string.Empty;
    public string TelemetryVersion { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string WineProton { get; set; } = string.Empty;
    public string Cpu { get; set; } = string.Empty;
    public int CpuLogicalCores { get; set; }
    public int ActiveLogicalCores { get; set; }
    public string ProcessAffinityMask { get; set; } = string.Empty;
    public bool? OnlyPhysicalCoresSetting { get; set; }
    public bool? AutoEmptyWorkingSet { get; set; }
    public string Gpu { get; set; } = string.Empty;
    public int GpuVramMb { get; set; }
    public string GpuApi { get; set; } = string.Empty;
    public int SystemRamMb { get; set; }
    public string DisplayResolution { get; set; } = string.Empty;
    public int? FpsLimit { get; set; }
    public int ClientModsCount { get; set; }
    public int? ServerModsCount { get; set; }
    public List<string> NativeHooks { get; set; } = new();
    public string EngineFixesBanner { get; set; } = string.Empty;
    public bool EngineFixesDisabledAll { get; set; }
}

public sealed class FrameSummaryDto
{
    public int Count { get; set; }
    public double DurationSec { get; set; }
    public double MeanDtMs { get; set; }
    public double P50DtMs { get; set; }
    public double P95DtMs { get; set; }
    public double P99DtMs { get; set; }
    public double MaxDtMs { get; set; }
    public double FpsP50 { get; set; }
    public double FpsP95 { get; set; }
    public int GcGen0Frames { get; set; }
    public double? MainThreadP50Ms { get; set; }
    public double? RenderThreadP50Ms { get; set; }
    public double? StageEarlyMeanMs { get; set; }
    public double? StageFixedMeanMs { get; set; }
    public double? StageUpdateMeanMs { get; set; }
    public double? StagePrelateMeanMs { get; set; }
    public double? StagePostlateMeanMs { get; set; }
    public double? StagePresentWaitMeanMs { get; set; }
    public double? MainCamMeanMs { get; set; }
    public double? OpticCamMeanMs { get; set; }
    public double? OtherCamsMeanMs { get; set; }
    public double? DrawCallsMean { get; set; }
    public double? SetpassMean { get; set; }
    public double? ShadowCastersMean { get; set; }
    public double? BotsAliveMean { get; set; }
    public double? BotsVisibleMean { get; set; }
    public double? BotsDormantMean { get; set; }
    public double? PhysicsBodiesMean { get; set; }
    public double? GpuUtilMeanPct { get; set; }
    public double? GpuClockMedianMhz { get; set; }
    public double? GpuTempMaxC { get; set; }
    public double? WarmupP50Ms { get; set; }
    public double? SteadyP50Ms { get; set; }
    public double? WarmupP95Ms { get; set; }
    public double? SteadyP95Ms { get; set; }
    public double? FpsCapSaturationPct { get; set; }
    public double? PresentWaitHighSharePct { get; set; }
    public double? PresentWaitLowMedianMs { get; set; }
    public double? PresentWaitHighMedianMs { get; set; }
    public double? SawtoothMedianDeltaMs { get; set; }
    public double? SawtoothLag1Autocorr { get; set; }
    public ScopedSplitDto ScopedSplit { get; set; }
}

public sealed class ScopedSplitDto
{
    public int UnscopedCount { get; set; }
    public double UnscopedP50Ms { get; set; }
    public double UnscopedP95Ms { get; set; }
    public int ScopedCount { get; set; }
    public double ScopedP50Ms { get; set; }
    public double ScopedP95Ms { get; set; }
    public double DeltaP50Ms { get; set; }
}

public sealed class StepTransitionDto
{
    public double TimeS { get; set; }
    public int Frame { get; set; }
    public string Metric { get; set; } = string.Empty;
    public double BeforeMedianMs { get; set; }
    public double AfterMedianMs { get; set; }
    public double DeltaMs { get; set; }
    public string CorrelatedChanges { get; set; } = string.Empty;
}

public sealed class PeriodicWaveDto
{
    public string Metric { get; set; } = string.Empty;
    public double PeriodMs { get; set; }
    public double FrequencyHz { get; set; }
    public double PeakToPeakMs { get; set; }
    public double AutocorrScore { get; set; }
    public string DominantStage { get; set; } = string.Empty;
}

public sealed class PeriodicSpikeChainDto
{
    public string Band { get; set; } = string.Empty; // "hitch" | "micro"
    public double ThresholdMs { get; set; }
    public int Count { get; set; }
    public double PeriodSec { get; set; }
    public double CvPct { get; set; }
    public double MedianSpikeMs { get; set; }
}

public sealed class SpikeRowDto
{
    public int Frame { get; set; }
    public double TimeS { get; set; }
    public double DtMs { get; set; }
    public double StageUpdateMs { get; set; }
    public double StagePrelateMs { get; set; }
    public double StagePostlateMs { get; set; }
    public double StagePresentWaitMs { get; set; }
    public int DrawCalls { get; set; }
    public int BotsAlive { get; set; }
    public int PhysicsBodies { get; set; }
    public int GcGen0Delta { get; set; }
    public string CauseHint { get; set; } = string.Empty;
}

public sealed class CovariateBucketDiffDto
{
    public string BucketLabel { get; set; } = string.Empty;
    public int CountA { get; set; }
    public double P50DtA { get; set; }
    public double MeanDrawsA { get; set; }
    public int CountB { get; set; }
    public double P50DtB { get; set; }
    public double MeanDrawsB { get; set; }
    public double DeltaP50Ms { get; set; }
    public double Ratio { get; set; }
}

public sealed class MemorySummaryDto
{
    public double? ProcessPrivateMb { get; set; }
    public double? ProcessWorkingSetMb { get; set; }
    public double? MonoUsedMb { get; set; }
    public double? CommitChargeMb { get; set; }
    public double? CommitLimitMb { get; set; }
    public double? DxgiLocalMb { get; set; }
    public double? DxgiBudgetMb { get; set; }
    public double? DxgiNonlocalMb { get; set; }
    public string GcMode { get; set; } = string.Empty;
    public int? AssetBundlesLoaded { get; set; }
    public int? ObjectsFactoryPoolsTotal { get; set; }
    public int? ObjectsFactoryStaleCrossRaid { get; set; }
    public int? ObjectsFactoryZombies { get; set; }
    public double? MipBudgetMb { get; set; }
    public double? MipDesiredMb { get; set; }
    public double? MipCurrentMb { get; set; }
    public double? MipDormantNonstreamMb { get; set; }
    public double? MipUploadRate10s { get; set; }
    public ulong? MipUploadsTotal { get; set; }
    public int? DuplicateRtGroups { get; set; }
    public int? ActiveClothCount { get; set; }
    // SPT 5.0 IL2CPP + CoreCLR .NET 10 runtime memory metrics
#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonPropertyName("coreclr_heap_mb")]
#endif
    public double? CoreClrHeapMb { get; set; }
#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonPropertyName("il2cpp_pool_live")]
#endif
    public int? Il2CppPoolLive { get; set; }
#if NET10_0_OR_GREATER
    [System.Text.Json.Serialization.JsonPropertyName("il2cpp_pool_displaced")]
#endif
    public int? Il2CppPoolDisplaced { get; set; }
    public int? ClassInjectorCount { get; set; }
}

public sealed class RaidLedgerRowDto
{
    public int RaidIndex { get; set; }
    public string Map { get; set; } = string.Empty;
    public double? DurationSec { get; set; }
    public double? LoadSec { get; set; }
    public double? UnloadSec { get; set; }
    public double? EndPrivateMb { get; set; }
    public double? EndMonoMb { get; set; }
    public double? EndNonstreamTexMb { get; set; }
    public int? EndBundles { get; set; }
    public int? EndPools { get; set; }
    public int? EndDontDestroyPools { get; set; }
    public double? EndDxgiLocalMb { get; set; }
    public double? EndDxgiNonlocalMb { get; set; }
    public ulong? MipUploadsDelta { get; set; }
}

public sealed class ErrorSummaryItemDto
{
    public long Count { get; set; }
    public string Source { get; set; } = string.Empty;
    public string AttributedAssembly { get; set; } = string.Empty;
    public string TopFrame { get; set; } = string.Empty;
    public List<string> ThrowingPatchers { get; set; } = new();
    public List<AncestorDmdDto> AncestorDmds { get; set; } = new();
    public bool KillsCoroutine { get; set; }
    public string CoroutineMethod { get; set; } = string.Empty;
    public bool IsNoise { get; set; }
    public int FirstFrame { get; set; }
    public int LastFrame { get; set; }
    public string Message { get; set; } = string.Empty;
    public string SampleStack { get; set; } = string.Empty;
}

public sealed class AncestorDmdDto
{
    public string Method { get; set; } = string.Empty;
    public int Depth { get; set; }
    public List<string> Owners { get; set; } = new();
}

public sealed class ModCpuAttributionDto
{
    public string Guid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public double MainInclusivePct { get; set; }
    public double MainSelfPct { get; set; }
    public double WorkerInclusivePct { get; set; }
}

public sealed class SubsystemSuspectsDto
{
    public string Subsystem { get; set; } = string.Empty;
    public List<string> Mods { get; set; } = new();
    public int PatchedMethodCount { get; set; }
    public int SameMethodCollisions { get; set; }
    public int SameTypeOverlaps { get; set; }
    public List<string> ApiTouches { get; set; } = new();
}

public sealed class HarmonyCollisionSummaryDto
{
    public string Kind { get; set; } = string.Empty; // "same_method" | "same_type"
    public string Target { get; set; } = string.Empty;
    public string Subsystem { get; set; } = string.Empty;
    public List<string> Owners { get; set; } = new();
    public List<string> RiskFlags { get; set; } = new();
}

public sealed class ModEntryDto
{
    public string Guid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ProductVersion { get; set; } = string.Empty;
    public string AssemblyName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public sealed class ConfigEntryDto
{
    public string Guid { get; set; } = string.Empty;
    public string PluginName { get; set; } = string.Empty;
    public string Section { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string DefaultValue { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

public sealed class GpuPassTimingDto
{
    public string Camera { get; set; } = string.Empty;
    public string Stage { get; set; } = string.Empty;
    public string PassName { get; set; } = string.Empty;
    public double MainCpuP50Ms { get; set; }
    public double RtCpuP50Ms { get; set; }
    public double GpuP50Ms { get; set; }
    public double GpuP95Ms { get; set; }
    public double GpuSharePct { get; set; }
    public int Dispatches { get; set; }
    public int Draws { get; set; }
    public double BufferUploadKb { get; set; }
    public double BufferReadbackKb { get; set; }
    public double BufferCpuMs { get; set; }
    public int UavHazards { get; set; }
    public string DispatchDims { get; set; } = string.Empty;
}

public sealed class ComputeBufferCallerDto
{
    public string OwnerAssembly { get; set; } = string.Empty;
    public string Caller { get; set; } = string.Empty;
    public string Op { get; set; } = string.Empty;
    public int CallsPerFrame { get; set; }
    public double CpuMsPerFrame { get; set; }
    public double BytesPerFrameKb { get; set; }
    public double MaxBufferSizeKb { get; set; }
    public bool IsSyncReadback { get; set; }
}

public sealed class GpuProbeResultDto
{
    public double DurationSec { get; set; }
    public int FramesSampled { get; set; }
    public int DisjointDrops { get; set; }
    public double TotalGpuP50Ms { get; set; }
    public double MeasuredPassesGpuP50Ms { get; set; }
    public int PassesClipped { get; set; }
    public double GpuClockMedianMhz { get; set; }
    public List<GpuPassTimingDto> Passes { get; set; } = new();
    public List<ComputeBufferCallerDto> ManagedBufferCallers { get; set; } = new();
    public List<Finding> Findings { get; set; } = new();
}

public sealed class CrashModuleDto
{
    public string Name { get; set; } = string.Empty;
    public string BaseHex { get; set; } = string.Empty;
    public uint ImageSize { get; set; }
    public uint Timestamp { get; set; }
    public string PdbGuid { get; set; } = string.Empty;
    public uint PdbAge { get; set; }
}

public sealed class CrashFrameDto
{
    public int Index { get; set; }
    public string IpHex { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string RvaHex { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string SourceLocation { get; set; } = string.Empty;
    public bool IsJitOrCave { get; set; }
}

public sealed class CrashRawRecord
{
    public int SchemaVersion { get; set; } = TelemetrySchema.CurrentVersion;
    public string CapturedUtc { get; set; } = string.Empty;
    public int Pid { get; set; }
    public uint Tid { get; set; }
    public string ThreadRole { get; set; } = string.Empty;
    public string ExceptionCodeHex { get; set; } = string.Empty;
    public string ExceptionName { get; set; } = string.Empty;
    public string FaultAddressHex { get; set; } = string.Empty;
    public string AccessKind { get; set; } = string.Empty;
    public string RipRegionKind { get; set; } = string.Empty; // "pe_module" | "jit_or_cave" | "unmapped"
    public string RipCodeHex { get; set; } = string.Empty;
    public int RipCodeOffset { get; set; }
    public string Disassembly { get; set; } = string.Empty;
    public Dictionary<string, string> Registers { get; set; } = new();
    public string Phase { get; set; } = string.Empty;
    public string ActivePlugin { get; set; } = string.Empty;
    public string WineProton { get; set; } = string.Empty;
    public string DeviceRemovedReasonHex { get; set; } = string.Empty;
    public List<CrashFrameDto> Stack { get; set; } = new();
    public List<string> RawStackQwords { get; set; } = new();
    public List<CrashModuleDto> Modules { get; set; } = new();
    public List<string> BlackBoxBreadcrumbs { get; set; } = new();
    public List<string> TdrEvents { get; set; } = new();
    public string MonoGcDescriptorMatch { get; set; } = string.Empty;
}

public sealed class PresentMonSummaryDto
{
    public int Frames { get; set; }
    public double PresentP50Ms { get; set; }
    public double PresentP95Ms { get; set; }
    public double FpsP50 { get; set; }
    public double CpuBusyP50Ms { get; set; }
    public double CpuWaitP50Ms { get; set; }
    public double GpuBusyP50Ms { get; set; }
    public double GpuWaitP50Ms { get; set; }
    public double GpuTimeP50Ms { get; set; }
    public string BottleneckHint { get; set; } = string.Empty;
}

public sealed class BundleSummary
{
    public int SchemaVersion { get; set; } = TelemetrySchema.CurrentVersion;
    public string SourceKind { get; set; } = "replay"; // "replay" | "capture" | "crash" | "raw_logs" | "triage"
    public SystemSummaryDto System { get; set; } = new();
    public SessionDeltaSummary SessionDelta { get; set; }
    public FrameSummaryDto Frames { get; set; } = new();
    public PresentMonSummaryDto PresentMon { get; set; }
    public MemorySummaryDto Memory { get; set; } = new();
    public List<Finding> Findings { get; set; } = new();
    public List<StepTransitionDto> StepTransitions { get; set; } = new();
    public List<PeriodicWaveDto> PeriodicWaves { get; set; } = new();
    public List<PeriodicSpikeChainDto> PeriodicSpikes { get; set; } = new();
    public List<SpikeRowDto> TopSpikes { get; set; } = new();
    public List<TimelineEvent> Timeline { get; set; } = new();
    public List<ErrorSummaryItemDto> TopErrors { get; set; } = new();
    public long TotalErrors { get; set; }
    public long RealErrors { get; set; }
    public long NoiseErrors { get; set; }
    public long GameplayFreezes { get; set; }
    public long LoadingStalls { get; set; }
    public long GameplayHitches { get; set; }
    public long LoadingHitches { get; set; }
    public long SampledHitches { get; set; }
    public long LowFpsBursts { get; set; }
    public List<ModCpuAttributionDto> ModCpuSummary { get; set; } = new();
    public List<RaidLedgerRowDto> SessionRaids { get; set; } = new();
    public List<SubsystemSuspectsDto> SubsystemSuspects { get; set; } = new();
    public List<HarmonyCollisionSummaryDto> HarmonyCollisions { get; set; } = new();
    // SPT 5.0 IL2CPP patch health (ModulePatch.Missing, SharedBodyGuard, [InlinedInto])
    public List<string> ModulePatchMissing { get; set; } = new();
    public int SharedBodyGuardActiveCount { get; set; }
    public int SharedBodyGuardSkippedCalls { get; set; }
    public int InlinedPatchedTargetsCount { get; set; }
    public List<ModEntryDto> Mods { get; set; } = new();
    public List<ConfigEntryDto> Configs { get; set; } = new();
    public List<SessionHeartbeatRow> SessionHeartbeat { get; set; } = new();
    public List<double> ChartTimeS { get; set; } = new();
    public List<double> ChartDtMs { get; set; } = new();
    public List<double> ChartUpdateMs { get; set; } = new();
    public List<double> ChartPostlateMs { get; set; } = new();
    public CrashRawRecord Crash { get; set; }
    public GpuProbeResultDto GpuProbe { get; set; }
    public string PreviousSessionNote { get; set; } = string.Empty;
    public List<string> RecentLocalCrashDumps { get; set; } = new();
    public List<string> LogHighlights { get; set; } = new();
}
