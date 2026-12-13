#if NET10_0_OR_GREATER
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Shared.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    WriteIndented = false)]
[JsonSerializable(typeof(BundleSummary))]
public partial class TelemetryCompactJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    WriteIndented = true)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(BundleSummary))]
[JsonSerializable(typeof(Finding))]
[JsonSerializable(typeof(List<Finding>))]
[JsonSerializable(typeof(SessionHeartbeatRow))]
[JsonSerializable(typeof(List<SessionHeartbeatRow>))]
[JsonSerializable(typeof(TimelineEvent))]
[JsonSerializable(typeof(List<TimelineEvent>))]
[JsonSerializable(typeof(SessionHistoryEntry))]
[JsonSerializable(typeof(List<SessionHistoryEntry>))]
[JsonSerializable(typeof(SessionDeltaSummary))]
[JsonSerializable(typeof(CrashRawRecord))]
[JsonSerializable(typeof(GpuProbeResultDto))]
[JsonSerializable(typeof(KnownIssuesCatalog))]
[JsonSerializable(typeof(List<CovariateBucketDiffDto>))]
[JsonSerializable(typeof(List<ErrorSummaryItemDto>))]
[JsonSerializable(typeof(List<ConfigEntryDto>))]
[JsonSerializable(typeof(List<ModEntryDto>))]
[JsonSerializable(typeof(List<HarmonyCollisionSummaryDto>))]
[JsonSerializable(typeof(List<SubsystemSuspectsDto>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
public partial class TelemetryJsonContext : JsonSerializerContext
{
}
#endif
