using System;
using System.IO;

namespace OdtTelemetry.Shared.Rendering;

/// <summary>
/// Produces a self-contained single-file interactive REPORT.html with zero external dependencies.
/// Accepts pre-serialized snake_case JSON of BundleSummary so both netstandard2.1 (Newtonsoft.Json)
/// and net10.0 NativeAOT (System.Text.Json) share the exact same HTML renderer.
/// </summary>
public static class ReportHtmlRenderer
{
    private const string Placeholder = "__TELEM_JSON__";

    public static string ReadEmbeddedTemplate()
    {
        var asm = typeof(ReportHtmlRenderer).Assembly;
        using var stream = asm.GetManifestResourceStream("OdtTelemetry.Shared.Resources.report_template.html");
        if (stream == null)
            throw new InvalidOperationException("Embedded report_template.html resource not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string RenderFromJson(string summaryJson)
    {
        string template = ReadEmbeddedTemplate();
        // Prevent any embedded "</script>" sequence in log/error strings from breaking the HTML script tag.
        string safeJson = (summaryJson ?? "{}").Replace("</", "<\\/");
        return template.Replace(Placeholder, safeJson);
    }

#if NET10_0_OR_GREATER
    public static string Render(Contracts.BundleSummary summary)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(
            summary ?? new Contracts.BundleSummary(),
            Serialization.TelemetryCompactJsonContext.Default.BundleSummary);
        return RenderFromJson(json);
    }
#endif
}
