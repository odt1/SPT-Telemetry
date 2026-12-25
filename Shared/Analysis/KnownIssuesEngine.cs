using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Shared.Analysis;

public sealed class KnownIssuesCatalog
{
    public int SchemaVersion { get; set; } = 2;
    public List<KnownIssueRule> Rules { get; set; } = new();
}

public sealed class KnownIssueRule
{
    public string Id { get; set; } = string.Empty;
    public string Severity { get; set; } = FindingSeverity.Medium;
    public string Category { get; set; } = "conflict";
    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Recommendation { get; set; } = string.Empty;
    public List<ModRequirement> RequireAllMods { get; set; } = new();
    public List<ConfigPredicate> ConfigChecks { get; set; } = new();
}

public sealed class ModRequirement
{
    public List<string> Tokens { get; set; } = new();
    public List<string> ExcludeTokens { get; set; } = new();
    public string MinVersion { get; set; }
    public string MaxVersion { get; set; }
}

public sealed class ConfigPredicate
{
    public string GuidContains { get; set; } = string.Empty;
    public string SectionContains { get; set; } = string.Empty;
    public string KeyContains { get; set; } = string.Empty;
    public string ExpectedValue { get; set; }
    public string NotValue { get; set; }
    public bool MatchIfMissing { get; set; }
}

/// <summary>
/// Declarative version-aware rules engine + universal hardware/OS/interop hazard evaluator.
/// Runs identically in ODT-Telemetry.dll and telem.exe.
/// </summary>
public static class KnownIssuesEngine
{
    private static readonly Regex InteropFailRx = new(
        @"(MissingMethodException|TypeLoadException|Could not find method|Method not found)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex D3dShaderErrorRx = new(
        @"(ComputeShader|Shader error in|DXGI_ERROR_DEVICE_REMOVED|DXGI_ERROR_DEVICE_HUNG|d3d11:\s*failed|CreateBuffer|UnorderedAccessView)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string ReadEmbeddedCatalogJson()
    {
        var asm = typeof(KnownIssuesEngine).Assembly;
        using var stream = asm.GetManifestResourceStream("OdtTelemetry.Shared.Resources.known_issues.json");
        if (stream == null) return string.Empty;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

#if NET10_0_OR_GREATER
    public static KnownIssuesCatalog LoadEmbeddedCatalog()
    {
        string raw = ReadEmbeddedCatalogJson();
        if (string.IsNullOrWhiteSpace(raw)) return new KnownIssuesCatalog();
        return System.Text.Json.JsonSerializer.Deserialize(raw, Serialization.TelemetryJsonContext.Default.KnownIssuesCatalog)
            ?? new KnownIssuesCatalog();
    }
#endif

    public static void EvaluateInto(BundleSummary summary, KnownIssuesCatalog catalog, IEnumerable<ModEntryDto> serverMods = null)
    {
        if (summary == null) return;
        var seen = new HashSet<string>(summary.Findings.Select(f => f.Id ?? string.Empty), StringComparer.OrdinalIgnoreCase);

        void AddUnique(Finding f)
        {
            if (string.IsNullOrEmpty(f.Id) || !seen.Add(f.Id)) return;
            summary.Findings.Add(f);
        }

        // 1. Hardware & OS hazards (universal, mod-agnostic)
        EvaluateSystemHazards(summary.System, AddUnique);

        // 2. Universal signal & pacing findings
        EvaluateSignalFindings(summary, AddUnique);

        // 3. Universal error / coroutine / interop / shader findings
        EvaluateErrorFindings(summary, AddUnique);

        // 4. Universal Harmony same-method & same-type conflict findings
        EvaluateHarmonyFindings(summary, AddUnique);

        // 5. Declarative mod/config catalog rules (version-aware)
        if (catalog != null && catalog.Rules != null)
        {
            var allMods = new List<ModEntryDto>(summary.Mods ?? new List<ModEntryDto>());
            if (serverMods != null) allMods.AddRange(serverMods);
            var configs = summary.Configs ?? new List<ConfigEntryDto>();

            foreach (var rule in catalog.Rules)
            {
                if (rule == null || string.IsNullOrEmpty(rule.Id)) continue;
                var matchedMods = new List<string>();
                if (!MatchesModRequirements(rule.RequireAllMods, allMods, matchedMods))
                    continue;
                if (!MatchesConfigPredicates(rule.ConfigChecks, configs))
                    continue;

                string detail = rule.Detail;
                if (matchedMods.Count > 0)
                    detail = $"{detail} Matched: {string.Join(", ", matchedMods.Distinct().Take(6))}.";

                AddUnique(new Finding
                {
                    Id = rule.Id,
                    Severity = rule.Severity,
                    Category = rule.Category,
                    Domain = "rules",
                    Title = rule.Title,
                    Detail = detail,
                    Recommendation = rule.Recommendation
                });
            }
        }

        // 6. Universal F10 hotkey collision check across all configs (only when Telemetry itself uses F10)
        var allCfgs = summary.Configs ?? new List<ConfigEntryDto>();
        var telemReplayKey = allCfgs.FirstOrDefault(c =>
            (c.Guid ?? string.Empty).IndexOf("odt.telemetry", StringComparison.OrdinalIgnoreCase) >= 0
            && (string.Equals((c.Key ?? string.Empty).Trim(), "Flush Instant Replay", StringComparison.OrdinalIgnoreCase)
                || ((c.Section ?? string.Empty).IndexOf("hotkey", StringComparison.OrdinalIgnoreCase) >= 0
                    && (c.Key ?? string.Empty).IndexOf("replay", StringComparison.OrdinalIgnoreCase) >= 0)));
        bool telemUsesF10 = telemReplayKey == null
            || string.IsNullOrWhiteSpace(telemReplayKey.Value)
            || Regex.IsMatch(telemReplayKey.Value, @"\bF10\b", RegexOptions.IgnoreCase);

        var f10Hits = telemUsesF10
            ? allCfgs
                .Where(c => !string.IsNullOrEmpty(c.Value)
                    && (c.Guid ?? string.Empty).IndexOf("odt.telemetry", StringComparison.OrdinalIgnoreCase) < 0
                    && Regex.IsMatch(c.Value, @"\bF10\b", RegexOptions.IgnoreCase)
                    && ((c.Key ?? string.Empty).IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0
                        || (c.Key ?? string.Empty).IndexOf("bind", StringComparison.OrdinalIgnoreCase) >= 0
                        || (c.Key ?? string.Empty).IndexOf("shortcut", StringComparison.OrdinalIgnoreCase) >= 0
                        || string.Equals(c.Value.Trim(), "F10", StringComparison.OrdinalIgnoreCase)))
                .Select(c => $"{c.PluginName} ({c.Section}:{c.Key}={c.Value})")
                .Distinct()
                .Take(5)
                .ToList()
            : new List<string>();

        if (f10Hits.Count > 0)
        {
            AddUnique(new Finding
            {
                Id = "CONFLICT_F10_HOTKEY",
                Severity = FindingSeverity.Medium,
                Category = "conflict",
                Domain = "configs",
                Title = "F10 hotkey collision detected in plugin configs",
                Detail = $"Other plugin config(s) are bound to F10: {string.Join("; ", f10Hits)}.",
                Recommendation = "Rebind either ODT-Telemetry's Replay Flush hotkey or the colliding mod's F10 keybind."
            });
        }

        summary.Findings.Sort((a, b) =>
        {
            int cmp = FindingSeverity.Rank(a.Severity).CompareTo(FindingSeverity.Rank(b.Severity));
            return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        });
    }

    private static void EvaluateSystemHazards(SystemSummaryDto sys, Action<Finding> add)
    {
        if (sys == null) return;

        if (sys.EngineFixesDisabledAll)
        {
            add(new Finding
            {
                Id = "ENGINEFIXES_DISABLED_ALL",
                Severity = FindingSeverity.High,
                Category = "config",
                Domain = "memory",
                Title = "EngineFixes optimizations are currently disabled (master OFF / disable-all ON)",
                Detail = "EngineFixes reported master_enabled=false or disabled_all=true, so all EngineFixes optimizations are bypassed in this capture.",
                Recommendation = "Re-enable EngineFixes in BepInEx F12 (Master Enabled = ON in 5.0, or Disable all fixes = OFF in 4.1) unless intentionally running an A/B comparison."
            });
        }

        if (sys.ActiveLogicalCores > 0 && sys.CpuLogicalCores > 0 && sys.ActiveLogicalCores < sys.CpuLogicalCores)
        {
            bool lowCores = sys.ActiveLogicalCores <= 6 || (sys.OnlyPhysicalCoresSetting == true && sys.CpuLogicalCores <= 12);
            if (lowCores)
            {
                add(new Finding
                {
                    Id = "HAZARD_LOW_CORE_AFFINITY",
                    Severity = FindingSeverity.Medium,
                    Category = "perf",
                    Domain = "system",
                    Title = $"Process restricted to {sys.ActiveLogicalCores}/{sys.CpuLogicalCores} logical CPU cores",
                    Detail = $"Process affinity mask {sys.ProcessAffinityMask} limits EFT to {sys.ActiveLogicalCores} threads (Use only physical cores = {sys.OnlyPhysicalCoresSetting?.ToString() ?? "unknown"}). On 4-6 core CPUs this starves Unity job workers, audio, and local AI mods.",
                    Recommendation = "Disable 'Use only physical cores' in EFT Game settings (and remove restrictive Process Lasso core pins)."
                });
            }
        }

        if (sys.AutoEmptyWorkingSet == true && sys.SystemRamMb >= 28000)
        {
            add(new Finding
            {
                Id = "ADVISORY_AUTOMATIC_RAM_CLEANER",
                Severity = FindingSeverity.Low,
                Category = "perf",
                Domain = "system",
                Title = "EFT Automatic RAM Cleaner (AutoEmptyWorkingSet) is ON with >= 28 GB RAM",
                Detail = $"System has {sys.SystemRamMb} MB RAM, yet EFT's Automatic RAM Cleaner trims working-set pages on raid spawn and menu transitions, causing unnecessary hard page faults.",
                Recommendation = "Disable 'Automatic RAM Cleaner' in EFT Game settings on systems with 32+ GB RAM."
            });
        }
    }

    private static void EvaluateSignalFindings(BundleSummary summary, Action<Finding> add)
    {
        foreach (var w in summary.PeriodicWaves ?? new List<PeriodicWaveDto>())
        {
            string metric = string.IsNullOrWhiteSpace(w.Metric) ? "unknown" : w.Metric;
            add(new Finding
            {
                Id = $"PERIODIC_FRAMETIME_WAVE_{SanitizeId(metric)}",
                Severity = FindingSeverity.Medium,
                Category = "perf",
                Domain = "frames",
                Title = FormattableString.Invariant($"Continuous periodic frame-time wave ({w.PeriodMs:F1} ms / {w.FrequencyHz:F2} Hz)"),
                Detail = FormattableString.Invariant($"{metric} exhibits a persistent {w.PeakToPeakMs:F2} ms peak-to-peak wave (autocorr={w.AutocorrScore:F2}, dominant stage={w.DominantStage})."),
                Recommendation = "Inspect timers, overlays, or background utilities polling at this frequency (or compare with a fresh client launch)."
            });
        }

        foreach (var c in summary.PeriodicSpikes ?? new List<PeriodicSpikeChainDto>())
        {
            string id = c.Band == "micro" ? "PERIODIC_MICRO_STUTTER" : "PERIODIC_HITCH_CHAIN";
            add(new Finding
            {
                Id = id,
                Severity = c.Band == "micro" ? FindingSeverity.Medium : FindingSeverity.High,
                Category = "perf",
                Domain = "frames",
                Title = FormattableString.Invariant($"Repeating {(c.Band == "micro" ? "micro-stutter" : "hitch")} every ~{c.PeriodSec:F1} s ({c.Count} spikes, median {c.MedianSpikeMs:F1} ms)"),
                Detail = FormattableString.Invariant($"Detected {c.Count} regular spikes >= {c.ThresholdMs:F0} ms at {c.PeriodSec:F2} s intervals (CV {c.CvPct:F1}%)."),
                Recommendation = "Check timer-driven mods (e.g. 30 s profiler flushes, 10 s scanners) or run 'telem explain' / 'telem waits' on the spike frames."
            });
        }

        if (summary.StepTransitions != null && summary.StepTransitions.Count > 0)
        {
            var top = summary.StepTransitions.OrderByDescending(s => Math.Abs(s.DeltaMs)).First();
            string corr = string.IsNullOrEmpty(top.CorrelatedChanges) ? string.Empty : $" Correlated: {top.CorrelatedChanges}.";
            add(new Finding
            {
                Id = "STAGE_REGIME_STEP_CHANGE",
                Severity = FindingSeverity.Medium,
                Category = "perf",
                Domain = "frames",
                Title = FormattableString.Invariant($"Mid-capture performance step shift at t={top.TimeS:F1}s ({top.Metric} {top.DeltaMs:+0.00;-0.00} ms)"),
                Detail = FormattableString.Invariant($"{top.Metric} shifted from {top.BeforeMedianMs:F2} ms to {top.AfterMedianMs:F2} ms at frame {top.Frame}.{corr}"),
                Recommendation = "Inspect events, physics bodies, bot awakening, or config flips around this timestamp via 'telem timeline'."
            });
        }
    }

    private static string FirstLineClean(string s, int maxLen = 220)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        int nl = s.IndexOfAny(new[] { '\r', '\n' });
        string first = (nl >= 0 ? s.Substring(0, nl) : s).Trim();
        return first.Length <= maxLen ? first : first.Substring(0, maxLen - 3) + "...";
    }

    private static void EvaluateErrorFindings(BundleSummary summary, Action<Finding> add)
    {
        foreach (var err in summary.TopErrors ?? new List<ErrorSummaryItemDto>())
        {
            string headline = FirstLineClean(err.Message);
            if (err.KillsCoroutine)
            {
                add(new Finding
                {
                    Id = $"COROUTINE_KILLED_{SanitizeId(err.CoroutineMethod)}",
                    Severity = FindingSeverity.High,
                    Category = "crash",
                    Domain = "errors",
                    Title = $"Unity coroutine permanently terminated: {err.CoroutineMethod}",
                    Detail = $"An uncaught exception ({err.Count}x, attributed to {err.AttributedAssembly}) crossed SetupCoroutine.InvokeMoveNext and stopped {err.CoroutineMethod}: {headline}",
                    Recommendation = "Even a single occurrence permanently kills this background loop for the rest of the raid. Check the full error & stack trace in the Errors section."
                });
            }

            if (InteropFailRx.IsMatch(err.Message ?? string.Empty))
            {
                add(new Finding
                {
                    Id = "MOD_INTEROP_PATCH_FAILED",
                    Severity = FindingSeverity.Medium,
                    Category = "conflict",
                    Domain = "errors",
                    Title = $"Plugin Harmony/interop target mismatch ({err.AttributedAssembly})",
                    Detail = $"{err.Count}x {headline}",
                    Recommendation = "Verify mod version compatibility between the failing plugin and its dependency (see Errors section for full stack trace)."
                });
            }

            if (D3dShaderErrorRx.IsMatch(err.Message ?? string.Empty))
            {
                add(new Finding
                {
                    Id = "D3D11_SHADER_OR_DEVICE_ERROR",
                    Severity = FindingSeverity.High,
                    Category = "visuals",
                    Domain = "errors",
                    Title = "D3D11 shader, ComputeShader, or GPU device error detected",
                    Detail = $"{err.Count}x {headline}",
                    Recommendation = "Check Player.log and recent shader/post-FX mod changes; inspect DXGI device-removed / TDR Event 4101 status."
                });
            }
        }
    }

    private static void EvaluateHarmonyFindings(BundleSummary summary, Action<Finding> add)
    {
        var contested = (summary.SubsystemSuspects ?? new List<SubsystemSuspectsDto>())
            .Where(s => !string.Equals(s.Subsystem, "Other", StringComparison.OrdinalIgnoreCase)
                && s.SameMethodCollisions > 0 && s.Mods.Count >= 2)
            .OrderByDescending(s => s.SameMethodCollisions)
            .Take(3)
            .ToList();

        if (contested.Count > 0)
        {
            string desc = string.Join("; ", contested.Select(c => $"{c.Subsystem} ({c.SameMethodCollisions} method collision(s): {string.Join(", ", c.Mods.Take(4))})"));
            add(new Finding
            {
                Id = "HARMONY_SUBSYSTEM_CONTESTED",
                Severity = FindingSeverity.Info,
                Category = "conflict",
                Domain = "harmony",
                Title = $"Multiple mods patch overlapping subsystems ({contested.Count} hotspot(s))",
                Detail = desc,
                Recommendation = "Use the Subsystem Suspects table or 'telem harmony' to inspect exact patch order and active configs."
            });
        }

        if (summary.ModulePatchMissing != null && summary.ModulePatchMissing.Count > 0)
        {
            var distinct = summary.ModulePatchMissing.Distinct(StringComparer.Ordinal).ToList();
            add(new Finding
            {
                Id = "IL2CPP_MODULE_PATCH_MISSING",
                Severity = FindingSeverity.High,
                Category = "conflict",
                Domain = "harmony",
                Title = $"SPT 5.0 ModulePatch failed to apply ({distinct.Count} missing patch(es))",
                Detail = $"Failed patches: {string.Join(", ", distinct.Take(10))}{(distinct.Count > 10 ? $" (+{distinct.Count - 10} more)" : "")}.",
                Recommendation = "An EFT update or mod version mismatch broke one or more ModulePatch targets. Check BepInEx/LogOutput.log for [Error:SPTushonka] entries."
            });
        }

        if (summary.SharedBodyGuardSkippedCalls > 0)
        {
            add(new Finding
            {
                Id = "IL2CPP_SHARED_BODY_GUARD_SKIPPED",
                Severity = FindingSeverity.Medium,
                Category = "conflict",
                Domain = "harmony",
                Title = $"Il2CppInterop SharedBodyGuard skipped {summary.SharedBodyGuardSkippedCalls} cross-method call(s) across {summary.SharedBodyGuardActiveCount} guarded patch(es)",
                Detail = "A mod patched a COMDAT-folded native method body shared by multiple C# methods; SharedBodyGuard had to filter out foreign callers at runtime.",
                Recommendation = "Inspect 'telem snap harmony' shared_body_guards to verify the mod targets a non-shared caller instead of a COMDAT-folded body."
            });
        }

        if (summary.InlinedPatchedTargetsCount > 0)
        {
            add(new Finding
            {
                Id = "IL2CPP_INLINED_PATCH_TARGETS",
                Severity = FindingSeverity.Info,
                Category = "conflict",
                Domain = "harmony",
                Title = $"{summary.InlinedPatchedTargetsCount} patched IL2CPP method(s) have [InlinedInto] or CallerCount(0)",
                Detail = "Native GameAssembly.dll callers may have inlined these methods and bypass Harmony/ModulePatch detours.",
                Recommendation = "Inspect inline_suspects in 'telem snap harmony' if a mod feature silently fails to trigger."
            });
        }
    }

    private static bool MatchesModRequirements(List<ModRequirement> reqs, List<ModEntryDto> mods, List<string> matchedOut)
    {
        if (reqs == null || reqs.Count == 0) return true;
        foreach (var req in reqs)
        {
            ModEntryDto hit = null;
            for (int i = 0; i < mods.Count; i++)
            {
                var m = mods[i];
                string hay = $"{m.Guid} {m.Name} {m.AssemblyName}".ToLowerInvariant();
                if (req.ExcludeTokens != null && req.ExcludeTokens.Any(ex => !string.IsNullOrEmpty(ex) && hay.IndexOf(ex, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;
                if (req.Tokens != null && req.Tokens.Any(tok => !string.IsNullOrEmpty(tok) && hay.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    if (!VersionInRange(m.Version, req.MinVersion, req.MaxVersion))
                        continue;
                    hit = m;
                    break;
                }
            }
            if (hit == null) return false;
            matchedOut.Add(string.IsNullOrEmpty(hit.Version) ? hit.Name : $"{hit.Name} {hit.Version}");
        }
        return true;
    }

    private static bool MatchesConfigPredicates(List<ConfigPredicate> checks, List<ConfigEntryDto> configs)
    {
        if (checks == null || checks.Count == 0) return true;
        foreach (var chk in checks)
        {
            var entry = configs.FirstOrDefault(c =>
                (string.IsNullOrEmpty(chk.GuidContains) || (c.Guid ?? string.Empty).IndexOf(chk.GuidContains, StringComparison.OrdinalIgnoreCase) >= 0 || (c.PluginName ?? string.Empty).IndexOf(chk.GuidContains, StringComparison.OrdinalIgnoreCase) >= 0)
                && (string.IsNullOrEmpty(chk.SectionContains) || (c.Section ?? string.Empty).IndexOf(chk.SectionContains, StringComparison.OrdinalIgnoreCase) >= 0)
                && (string.IsNullOrEmpty(chk.KeyContains) || (c.Key ?? string.Empty).IndexOf(chk.KeyContains, StringComparison.OrdinalIgnoreCase) >= 0));

            if (entry == null)
            {
                if (!chk.MatchIfMissing) return false;
                continue;
            }

            string val = (entry.Value ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(chk.ExpectedValue) && !string.Equals(val, chk.ExpectedValue, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(chk.NotValue) && string.Equals(val, chk.NotValue, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public static bool VersionInRange(string versionStr, string minVer, string maxVer)
    {
        if (string.IsNullOrEmpty(minVer) && string.IsNullOrEmpty(maxVer)) return true;
        if (!TryParseSemver(versionStr, out var v)) return true;
        if (!string.IsNullOrEmpty(minVer) && TryParseSemver(minVer, out var lo) && v < lo) return false;
        if (!string.IsNullOrEmpty(maxVer) && TryParseSemver(maxVer, out var hi) && v > hi) return false;
        return true;
    }

    private static bool TryParseSemver(string raw, out Version parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
            trimmed = trimmed.Substring(1);
        int cut = trimmed.IndexOfAny(new[] { '+', '-', ' ' });
        string core = cut >= 0 ? trimmed.Substring(0, cut) : trimmed;
        if (!Version.TryParse(core.Trim(), out var v)) return false;
        parsed = new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        return true;
    }

    private static string SanitizeId(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "UNKNOWN";
        var chars = text.Where(c => char.IsLetterOrDigit(c) || c == '_').Take(32).ToArray();
        return chars.Length > 0 ? new string(chars).ToUpperInvariant() : "UNKNOWN";
    }
}
