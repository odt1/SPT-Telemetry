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
[JsonSerializable(typeof(PresentMonSummaryDto))]
[JsonSerializable(typeof(CrashRawRecord))]
[JsonSerializable(typeof(GpuProbeResultDto))]
[JsonSerializable(typeof(KnownIssuesCatalog))]
public partial class TelemetryJsonContext : JsonSerializerContext
{
}
#endif
