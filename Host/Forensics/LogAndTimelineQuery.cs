using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Host.Forensics;

/// <summary>
/// Offline replay drill-down queries: logs (including nested logs/eft/log_*/* & frame-window matching),
/// timeline, errors, harmony, configs, and compact multi-domain snap --from --summary.
/// </summary>
internal static class LogAndTimelineQuery
{
    private static readonly TimeSpan UserRegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex PlayerUnloadRx = new(
        @"(Unloading \d+ Unused Serialized files.*|Total:\s*[0-9.]+\s*ms.*|Loaded Objects now:\s*\d+)",
        RegexOptions.Compiled);

    private static readonly Regex TracesMilestoneRx = new(
        @"(TRACE-GamePrepare|MapLoading|PoolsCreating|SpawnLoot|BotCreation|OnGameStarted)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WallTimeRx = new(
        @"(\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?)",
        RegexOptions.Compiled);

    public static List<string> ResolveLogFiles(CaptureHandle cap, string fileSelector)
    {
        string sel = (fileSelector ?? "all").Trim().ToLowerInvariant();
        var allFiles = cap.ListFiles();
        var results = new List<string>();

        bool MatchExact(string f, string name) =>
            f.Equals($"logs/{name}", StringComparison.OrdinalIgnoreCase)
            || f.Equals(name, StringComparison.OrdinalIgnoreCase)
            || f.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase);

        if (sel is "logoutput" or "bepinex" or "all")
            results.AddRange(allFiles.Where(f => MatchExact(f, "LogOutput.log")));
        if (sel is "player" or "all")
            results.AddRange(allFiles.Where(f => MatchExact(f, "Player.log")));
        if (sel is "player-prev" or "prev" or "all")
            results.AddRange(allFiles.Where(f => MatchExact(f, "Player-prev.log")));
        if (sel is "spt" or "server" or "all")
            results.AddRange(allFiles.Where(f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && f.IndexOf("spt", StringComparison.OrdinalIgnoreCase) >= 0 && f.IndexOf("logs/", StringComparison.OrdinalIgnoreCase) >= 0));
        if (sel is "tushonka" or "loader" or "all")
            results.AddRange(allFiles.Where(f =>
                f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) &&
                (MatchExact(f, "tushonka.log") ||
                 f.IndexOf("tushonka.fault.", StringComparison.OrdinalIgnoreCase) >= 0)));

        if (sel.StartsWith("eft:", StringComparison.OrdinalIgnoreCase) || sel == "all")
        {
            string sub = sel.StartsWith("eft:", StringComparison.OrdinalIgnoreCase) ? sel.Substring(4) : "all";
            var eftLogs = allFiles.Where(f =>
                f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                && (f.StartsWith("logs/eft/", StringComparison.OrdinalIgnoreCase) || f.Contains("/log_", StringComparison.OrdinalIgnoreCase)));
            if (sub == "all")
                results.AddRange(eftLogs);
            else
                results.AddRange(eftLogs.Where(f => f.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string QueryLogs(
        CaptureHandle cap,
        string fileSelector,
        string grepPattern,
        int? aroundFrame,
        double? aroundTimeS,
        double windowSec,
        int limit,
        bool unloadsOnly = false,
        bool tracesOnly = false)
    {
        var files = ResolveLogFiles(cap, fileSelector);
        if (files.Count == 0)
            return $"No log files matched selector '{fileSelector}' in '{cap.CaptureId}'.\n";

        Regex grepRx = !string.IsNullOrEmpty(grepPattern)
            ? new Regex(grepPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout)
            : null;
        if (unloadsOnly) grepRx = PlayerUnloadRx;
        if (tracesOnly) grepRx = TracesMilestoneRx;

        int? targetFrame = aroundFrame;
        TimeSpan? targetTod = null;
        if (aroundFrame.HasValue || aroundTimeS.HasValue)
        {
            var frames = cap.ReadFrames();
            if (frames.Count > 0)
            {
                FrameRow matched = frames[0];
                if (aroundFrame.HasValue)
                {
                    matched = frames.OrderBy(r => Math.Abs(r.Frame - aroundFrame.Value)).First();
                    targetFrame = matched.Frame;
                }
                else if (aroundTimeS.HasValue)
                {
                    matched = frames.OrderBy(r => Math.Abs(r.TimeS - aroundTimeS.Value)).First();
                    targetFrame = matched.Frame;
                }

                // Anchor wall clock directly from status.json captured_at_utc against last frame
                string capUtc = ReadCapturedUtcFast(cap);
                if (!string.IsNullOrEmpty(capUtc) && DateTime.TryParse(capUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var capDt))
                {
                    double deltaFromEnd = frames[frames.Count - 1].TimeS - matched.TimeS;
                    DateTime estLocal = capDt.ToLocalTime().AddSeconds(-deltaFromEnd);
                    targetTod = estLocal.TimeOfDay;
                }
            }
        }

        Regex frameTokenRx = targetFrame.HasValue
            ? new Regex($@"(\[{targetFrame.Value}\]|\bF{targetFrame.Value}\b)", RegexOptions.Compiled)
            : null;

        var sb = new StringBuilder(2048);
        sb.Append("# Logs Query: `").Append(cap.CaptureId).Append("` (").Append(files.Count).Append(" file(s))\n\n");
        int emitted = 0;

        foreach (string f in files)
        {
            string raw = cap.ReadText(f, 16L * 1024L * 1024L);
            if (string.IsNullOrEmpty(raw)) continue;
            string[] lines = raw.Split('\n');
            var fileHits = new List<string>();

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (grepRx != null && !grepRx.IsMatch(line)) continue;

                if (aroundFrame.HasValue || aroundTimeS.HasValue)
                {
                    bool frameHit = frameTokenRx != null && frameTokenRx.IsMatch(line);
                    bool timeHit = false;
                    if (!frameHit && targetTod.HasValue)
                    {
                        var tm = WallTimeRx.Match(line);
                        if (tm.Success && TimeSpan.TryParse(tm.Groups[1].Value, CultureInfo.InvariantCulture, out var tod))
                        {
                            double diff = Math.Abs((tod - targetTod.Value).TotalSeconds);
                            if (diff > 43200.0) diff = 86400.0 - diff;
                            timeHit = diff <= windowSec;
                        }
                    }
                    if (!frameHit && !timeHit) continue;
                }

                fileHits.Add($"L{i + 1}: {line}");
                emitted++;
                if (emitted >= limit) break;
            }

            if (fileHits.Count > 0)
            {
                sb.Append("## `").Append(f).Append("` (").Append(fileHits.Count).Append(" hit(s))\n```\n");
                foreach (string h in fileHits) sb.AppendLine(h);
                sb.Append("```\n\n");
            }
            if (emitted >= limit) break;
        }

        if (emitted == 0) sb.Append("No matching log lines.\n");
        else if (emitted >= limit) sb.Append($"*(truncated at --limit {limit})*\n");
        return sb.ToString();
    }

    public static string QueryTimeline(CaptureHandle cap, int? frameFrom, int? frameTo, double? lastSec, int limit = 120)
    {
        var sum = cap.BuildSummary();
        var items = sum.Timeline;
        if (frameFrom.HasValue) items = items.Where(e => e.Frame >= frameFrom.Value).ToList();
        if (frameTo.HasValue) items = items.Where(e => e.Frame <= frameTo.Value).ToList();
        if (lastSec.HasValue && items.Any(e => e.TimeS.HasValue))
        {
            double maxT = items.Where(e => e.TimeS.HasValue).Max(e => e.TimeS.Value);
            double cutoff = maxT - lastSec.Value;
            items = items.Where(e => !e.TimeS.HasValue || e.TimeS.Value >= cutoff).ToList();
        }

        var sb = new StringBuilder(2048);
        sb.Append("# Timeline: `").Append(cap.CaptureId).Append("` (").Append(items.Count).Append(" event(s))\n\n");
        sb.Append("| Time s | Frame | Kind | Source | Summary |\n|---:|---:|---|---|---|\n");
        foreach (var e in items.TakeLast(limit))
        {
            string ts = e.TimeS.HasValue ? e.TimeS.Value.ToString("F2") : e.Utc;
            sb.Append("| ").Append(ts).Append(" | ").Append(e.Frame).Append(" | `").Append(e.Kind)
                .Append("` | ").Append(e.Source).Append(" | ").Append(e.Summary.Replace("|", "\\|")).Append(" |\n");
        }
        return sb.ToString();
    }

    public static string QueryErrors(CaptureHandle cap, string filterRegex, bool excludeNoise, bool dedupe, int? sinceFrame, int limit = 30)
    {
        var sum = cap.BuildSummary();
        IEnumerable<ErrorSummaryItemDto> seq = sum.TopErrors;
        if (excludeNoise) seq = seq.Where(e => !e.IsNoise);
        if (sinceFrame.HasValue) seq = seq.Where(e => e.LastFrame >= sinceFrame.Value || e.LastFrame == 0);
        if (!string.IsNullOrEmpty(filterRegex))
        {
            var rx = new Regex(filterRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout);
            seq = seq.Where(e => rx.IsMatch(e.Message ?? "") || rx.IsMatch(e.AttributedAssembly ?? "") || rx.IsMatch(e.SampleStack ?? ""));
        }

        var list = seq.ToList();
        if (dedupe)
        {
            list = list
                .GroupBy(e => $"{e.AttributedAssembly}|{NormalizeFirstLine(e.Message)}", StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var best = g.OrderByDescending(x => x.SampleStack?.Length ?? 0).First();
                    var coroWinner = g.FirstOrDefault(x => x.KillsCoroutine);
                    return new ErrorSummaryItemDto
                    {
                        Count = g.Sum(x => x.Count),
                        Source = best.Source,
                        AttributedAssembly = best.AttributedAssembly,
                        TopFrame = best.TopFrame,
                        KillsCoroutine = coroWinner != null,
                        CoroutineMethod = coroWinner?.CoroutineMethod ?? string.Empty,
                        IsNoise = g.All(x => x.IsNoise),
                        FirstFrame = g.Where(x => x.FirstFrame > 0).Select(x => x.FirstFrame).DefaultIfEmpty(0).Min(),
                        LastFrame = g.Max(x => x.LastFrame),
                        Message = best.Message,
                        SampleStack = best.SampleStack
                    };
                })
                .OrderByDescending(e => e.KillsCoroutine)
                .ThenByDescending(e => e.Count)
                .ToList();
        }

        var sb = new StringBuilder(2048);
        sb.Append("# Errors: `").Append(cap.CaptureId).Append("` (").Append(list.Count).Append(" bucket(s), ")
            .Append(sum.RealErrors).Append(" real / ").Append(sum.NoiseErrors).Append(" noise)\n\n");
        sb.Append("| Count | Source | Attributed | Frames | Flags | Message |\n|---:|---|---|---|---|---|\n");
        foreach (var e in list.Take(limit))
        {
            string flags = e.KillsCoroutine ? $"COROUTINE_KILLED:{e.CoroutineMethod}" : (e.IsNoise ? "noise" : "-");
            string fRange = e.FirstFrame > 0 ? $"{e.FirstFrame}..{e.LastFrame}" : "-";
            sb.Append("| ").Append(e.Count).Append(" | ").Append(e.Source).Append(" | **").Append(e.AttributedAssembly)
                .Append("** | ").Append(fRange).Append(" | ").Append(flags).Append(" | ")
                .Append(NormalizeFirstLine(e.Message).Replace("|", "\\|")).Append(" |\n");
        }
        return sb.ToString();
    }

    public static string QueryHarmony(CaptureHandle cap, string targetRegex, string ownerRegex, bool collisionsOnly, bool showSubsystems, int limit = 80)
    {
        var sb = new StringBuilder(2048);
        sb.Append("# Harmony Audit: `").Append(cap.CaptureId).Append("`\n\n");
        if (showSubsystems)
        {
            var sum = cap.BuildSummary();
            sb.Append("| Subsystem | Mods | Patches | Method Collisions | Type Overlaps |\n|---|---|---:|---:|---:|\n");
            foreach (var sub in sum.SubsystemSuspects)
                sb.Append("| ").Append(sub.Subsystem).Append(" | ").Append(string.Join(", ", sub.Mods))
                    .Append(" | ").Append(sub.PatchedMethodCount).Append(" | ").Append(sub.SameMethodCollisions)
                    .Append(" | ").Append(sub.SameTypeOverlaps).Append(" |\n");
            return sb.ToString();
        }

        using var doc = cap.ReadSnapshot("harmony");
        if (doc == null) return "No harmony.json snapshot found.\n";

        var tRx = !string.IsNullOrEmpty(targetRegex) ? new Regex(targetRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout) : null;
        var oRx = !string.IsNullOrEmpty(ownerRegex) ? new Regex(ownerRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout) : null;

        var rows = new List<(string Target, string[] Owners, string Kind)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (doc.RootElement.TryGetProperty("collisions", out var colArr) && colArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in colArr.EnumerateArray())
            {
                string t = c.TryGetProperty("target", out var tp) ? tp.GetString() : string.Empty;
                var owners = c.TryGetProperty("owners", out var op) && op.ValueKind == JsonValueKind.Array
                    ? op.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).ToArray()
                    : Array.Empty<string>();
                if (seen.Add(t)) rows.Add((t, owners, "collision"));
            }
        }

        if (!collisionsOnly && doc.RootElement.TryGetProperty("all_targets", out var at) && at.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in at.EnumerateObject())
            {
                if (!seen.Add(prop.Name)) continue;
                var owners = prop.Value.ValueKind == JsonValueKind.Array
                    ? prop.Value.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).ToArray()
                    : Array.Empty<string>();
                rows.Add((prop.Name, owners, owners.Length > 1 ? "collision" : "single"));
            }
        }

        var filtered = rows.Where(r =>
            (tRx == null || tRx.IsMatch(r.Target))
            && (oRx == null || r.Owners.Any(o => oRx.IsMatch(o)))).Take(limit).ToList();

        sb.Append($"Showing {filtered.Count} matching target(s):\n\n");
        foreach (var r in filtered)
            sb.Append("- `").Append(r.Target).Append("` <- [").Append(string.Join(", ", r.Owners)).Append("] (").Append(r.Kind).Append(")\n");
        return sb.ToString();
    }

    public static string QueryConfigs(CaptureHandle cap, string guidFilter, string grepRegex, bool changedOnly, int limit = 120)
    {
        var sum = cap.BuildSummary();
        IEnumerable<ConfigEntryDto> seq = sum.Configs;
        if (changedOnly) seq = seq.Where(c => !c.IsDefault);
        if (!string.IsNullOrEmpty(guidFilter))
            seq = seq.Where(c => (c.Guid ?? "").IndexOf(guidFilter, StringComparison.OrdinalIgnoreCase) >= 0 || (c.PluginName ?? "").IndexOf(guidFilter, StringComparison.OrdinalIgnoreCase) >= 0);
        if (!string.IsNullOrEmpty(grepRegex))
        {
            var rx = new Regex(grepRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout);
            seq = seq.Where(c => rx.IsMatch(c.Key ?? "") || rx.IsMatch(c.Section ?? "") || rx.IsMatch(c.Value ?? ""));
        }

        var list = seq.Take(limit).ToList();
        var sb = new StringBuilder(2048);
        sb.Append("# Configs: `").Append(cap.CaptureId).Append("` (").Append(list.Count).Append(" shown / ").Append(sum.Configs.Count).Append(" total)\n\n");
        sb.Append("| GUID | Section | Key | Value | Default |\n|---|---|---|---|---|\n");
        foreach (var c in list)
            sb.Append("| `").Append(c.Guid).Append("` | ").Append(c.Section).Append(" | `").Append(c.Key)
                .Append("` | `").Append(c.Value).Append("` | `").Append(c.DefaultValue).Append("` |\n");
        return sb.ToString();
    }

    public static string SummarizeOfflineDomains(CaptureHandle cap, string[] domains)
    {
        var sb = new StringBuilder(2048);
        sb.Append("# Offline Snapshot Summary: `").Append(cap.CaptureId).Append("`\n\n");
        var sum = cap.BuildSummary();

        foreach (string rawD in domains)
        {
            string d = rawD.Trim().ToLowerInvariant();
            sb.Append("## `").Append(d).Append("`\n");
            switch (d)
            {
                case "memory":
                    sb.Append($"- Private={FmtOpt(sum.Memory.ProcessPrivateMb, " MB")}, Mono={FmtOpt(sum.Memory.MonoUsedMb, " MB")}, GC=`{(string.IsNullOrEmpty(sum.Memory.GcMode) ? "-" : sum.Memory.GcMode)}`, DXGI Local={FmtOpt(sum.Memory.DxgiLocalMb)}/{FmtOpt(sum.Memory.DxgiBudgetMb, " MB")}, NonLocal={FmtOpt(sum.Memory.DxgiNonlocalMb, " MB")}, Bundles={FmtOptI(sum.Memory.AssetBundlesLoaded)}, Pools={FmtOptI(sum.Memory.ObjectsFactoryPoolsTotal)} (stale={FmtOptI(sum.Memory.ObjectsFactoryStaleCrossRaid)}, zombie={FmtOptI(sum.Memory.ObjectsFactoryZombies)})\n");
                    if (!string.IsNullOrEmpty(sum.System.EngineFixesBanner))
                        sb.Append($"- EngineFixes: {sum.System.EngineFixesBanner}\n");
                    break;
                case "mipstreaming":
                    sb.Append($"- Budget={FmtOpt(sum.Memory.MipBudgetMb, " MB")}, Desired={FmtOpt(sum.Memory.MipDesiredMb, " MB")}, Current={FmtOpt(sum.Memory.MipCurrentMb, " MB")}, Dormant={FmtOpt(sum.Memory.MipDormantNonstreamMb, " MB")}, Rate10s={FmtOpt(sum.Memory.MipUploadRate10s, "/s")}, TotalUploads={(sum.Memory.MipUploadsTotal.HasValue ? sum.Memory.MipUploadsTotal.Value.ToString(CultureInfo.InvariantCulture) : "-")}\n");
                    break;
                case "shadows":
                    SummarizeShadowsJson(sb, cap);
                    break;
                case "scene":
                    SummarizeSceneJson(sb, cap);
                    break;
                case "errors":
                    sb.Append(QueryErrors(cap, null, excludeNoise: true, dedupe: true, sinceFrame: null, limit: 10));
                    break;
                case "harmony":
                    sb.Append(QueryHarmony(cap, null, null, collisionsOnly: false, showSubsystems: true));
                    break;
                case "configs":
                    sb.Append(QueryConfigs(cap, null, null, changedOnly: true, limit: 25));
                    break;
                default:
                    using (var doc = cap.ReadSnapshot(d))
                    {
                        if (doc == null) sb.Append("- *(snapshot not present)*\n");
                        else
                        {
                            var keys = doc.RootElement.ValueKind == JsonValueKind.Object
                                ? doc.RootElement.EnumerateObject().Select(p => $"{p.Name}={BriefVal(p.Value)}").Take(12)
                                : new[] { doc.RootElement.ValueKind.ToString() };
                            sb.Append("- ").Append(string.Join(", ", keys)).Append('\n');
                        }
                    }
                    break;
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static void SummarizeShadowsJson(StringBuilder sb, CaptureHandle cap)
    {
        using var doc = cap.ReadSnapshot("shadows");
        if (doc == null) { sb.Append("- *(shadows.json not present)*\n"); return; }
        var r = doc.RootElement;
        string mode = "?", res = "?", cascades = null, dist = null;
        if (r.TryGetProperty("sun", out var sun) && sun.ValueKind == JsonValueKind.Object)
        {
            if (sun.TryGetProperty("light", out var lt) && lt.ValueKind == JsonValueKind.Object)
            {
                if (lt.TryGetProperty("shadows", out var sm)) mode = sm.ToString();
                if (lt.TryGetProperty("shadow_resolution", out var sr)) res = sr.ToString();
            }
            if (mode == "?" && sun.TryGetProperty("shadows", out var sm2)) mode = sm2.ToString();
            if (res == "?" && sun.TryGetProperty("resolution", out var sr2)) res = sr2.ToString();
        }
        if (r.TryGetProperty("quality", out var q) && q.ValueKind == JsonValueKind.Object)
        {
            if (q.TryGetProperty("shadow_resolution", out var qsr)) res = qsr.ToString();
            if (q.TryGetProperty("shadow_cascades", out var qc)) cascades = qc.ToString();
            if (q.TryGetProperty("shadow_distance", out var qd)) dist = qd.ToString();
        }
        sb.Append($"- Sun shadows: mode=`{(mode == "?" ? "none" : mode)}`, res=`{res}`");
        if (cascades != null) sb.Append($", cascades=`{cascades}`");
        if (dist != null) sb.Append($", dist=`{dist}m`");
        sb.Append('\n');

        JsonElement casters;
        if ((r.TryGetProperty("shadow_caster_census", out casters) || r.TryGetProperty("casters", out casters))
            && casters.ValueKind == JsonValueKind.Object)
        {
            bool skippedFast = (casters.TryGetProperty("skipped_fast", out var sf) && sf.ValueKind == JsonValueKind.True)
                || (casters.TryGetProperty("skipped_in_fast_replay", out var sf2) && sf2.ValueKind == JsonValueKind.True);
            if (skippedFast)
            {
                sb.Append("- Shadow caster census: *(skipped in fast mode)*\n");
            }
            else
            {
                string tot = casters.TryGetProperty("total_active", out var ta) ? ta.ToString()
                    : (casters.TryGetProperty("total_shadow_casters", out var tsc) ? tsc.ToString()
                    : (casters.TryGetProperty("total", out var t2) ? t2.ToString() : null));
                if (!string.IsNullOrEmpty(tot))
                {
                    sb.Append($"- Active shadow casters: `{tot}`");
                    if ((casters.TryGetProperty("distance_buckets", out var db) || casters.TryGetProperty("by_distance", out db)) && db.ValueKind == JsonValueKind.Object)
                    {
                        var parts = db.EnumerateObject().Select(p => $"{p.Name}={p.Value}").Take(6);
                        sb.Append(" | Distance buckets: ").Append(string.Join(", ", parts));
                    }
                    sb.Append('\n');
                }
                if (casters.TryGetProperty("top_shaders", out var ts) && ts.ValueKind == JsonValueKind.Array)
                {
                    var top = ts.EnumerateArray().Take(5).Select(x =>
                        x.ValueKind == JsonValueKind.Object
                            ? $"{(x.TryGetProperty("shader", out var sn) ? sn.GetString() : "?")}={((x.TryGetProperty("count", out var sc)) ? sc.ToString() : "?")}"
                            : x.ToString());
                    sb.Append("- Top caster shaders: ").Append(string.Join(", ", top)).Append('\n');
                }
            }
        }
    }

    private static void SummarizeSceneJson(StringBuilder sb, CaptureHandle cap)
    {
        using var doc = cap.ReadSnapshot("scene");
        if (doc == null) { sb.Append("- *(scene.json not present)*\n"); return; }
        var r = doc.RootElement;
        int cams = r.TryGetProperty("cameras", out var ca) && ca.ValueKind == JsonValueKind.Array ? ca.GetArrayLength() : 0;
        string rtInfo = r.TryGetProperty("render_textures", out var rts) && rts.ValueKind == JsonValueKind.Object
            ? $"count={BriefVal(rts.TryGetProperty("total_count", out var tc) ? tc : default)}, total_mb={BriefVal(rts.TryGetProperty("total_mb", out var tm) ? tm : default)}"
            : "?";
        sb.Append($"- Cameras={cams}, RenderTextures({rtInfo})\n");
    }

    private static string BriefVal(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Undefined => "?",
        JsonValueKind.Array => $"[{e.GetArrayLength()}]",
        JsonValueKind.Object => $"{{{e.EnumerateObject().Count()} keys}}",
        _ => e.ToString()
    };

    private static string NormalizeFirstLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        int nl = s.IndexOfAny(new[] { '\r', '\n' });
        string first = nl >= 0 ? s.Substring(0, nl) : s;
        return first.Replace("System.NullReferenceException:", "NullReferenceException:").Trim();
    }

    private static string ReadCapturedUtcFast(CaptureHandle cap)
    {
        using var doc = cap.ReadJson("status.json");
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
        var root = doc.RootElement;
        if (root.TryGetProperty("captured_at_utc", out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString() ?? string.Empty;
        if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object)
        {
            if (st.TryGetProperty("captured_at_utc", out var v2) && v2.ValueKind == JsonValueKind.String)
                return v2.GetString() ?? string.Empty;
            if (st.TryGetProperty("utc", out var v3) && v3.ValueKind == JsonValueKind.String)
                return v3.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static string FmtOpt(double? v, string suffix = "") =>
        v.HasValue ? v.Value.ToString("F1", CultureInfo.InvariantCulture) + suffix : "-";

    private static string FmtOptI(int? v) =>
        v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "-";
}
