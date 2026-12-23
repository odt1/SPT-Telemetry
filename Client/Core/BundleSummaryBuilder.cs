using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;

namespace OdtTelemetry.Core;

/// <summary>
/// Builds a canonical Telemetry.Shared BundleSummary from in-process replay captures or prior-crash
/// records, runs SignalAnalyzer + KnownIssuesEngine, and renders the slim inverted-pyramid SUMMARY.md
/// and self-contained single-file interactive REPORT.html (always privacy-scrubbed before HTML embedding).
/// </summary>
internal static class BundleSummaryBuilder
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerSettings SnakeCompactSettings = new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() },
        NullValueHandling = NullValueHandling.Ignore,
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    };

    private static KnownIssuesCatalog _cachedCatalog;

    private static KnownIssuesCatalog GetCatalog()
    {
        if (_cachedCatalog != null) return _cachedCatalog;
        try
        {
            string raw = KnownIssuesEngine.ReadEmbeddedCatalogJson();
            if (!string.IsNullOrWhiteSpace(raw))
                _cachedCatalog = JsonConvert.DeserializeObject<KnownIssuesCatalog>(raw, SnakeCompactSettings);
        }
        catch { }
        _cachedCatalog ??= new KnownIssuesCatalog();
        return _cachedCatalog;
    }

    internal static BundleSummary BuildForReplay(
        CaptureHandle handle,
        ReplayDiagnosticPayload payload,
        FrameSample[] frames,
        string statusJsonText,
        Dictionary<string, string> serializedByKey,
        IReadOnlyList<SessionHeartbeatRow> heartbeatRows,
        SessionDeltaSummary sessionDelta,
        string previousSessionNote)
    {
        var summary = new BundleSummary
        {
            SchemaVersion = TelemetrySchema.CurrentVersion,
            SourceKind = "replay",
            SessionDelta = sessionDelta,
            PreviousSessionNote = previousSessionNote ?? string.Empty
        };

        if (heartbeatRows != null && heartbeatRows.Count > 0)
            summary.SessionHeartbeat = heartbeatRows.ToList();

        // 1. System / Status
        var sys = summary.System;
        sys.CaptureId = handle?.Id ?? "replay";
        sys.CapturedUtc = payload?.CapturedAtUtc ?? DateTime.UtcNow.ToString("O");

        var serverMods = new List<ModEntryDto>();
        if (!string.IsNullOrEmpty(statusJsonText))
        {
            try
            {
                var root = JObject.Parse(statusJsonText);
                var st = root["status"] as JObject;
                var sysObj = root["system"] as JObject;
                var memObj = sysObj?["memory"] as JObject;
                var affObj = sysObj?["cpu_affinity"] as JObject;
                var dispObj = sysObj?["display"] as JObject;
                var eftGfx = sysObj?["eft_graphics"] as JObject;
                var eftGame = sysObj?["eft_game"] as JObject;
                var srvMods = root["server_mods"] as JObject;

                sys.Map = st?.Value<string>("map") ?? "unknown";
                sys.InRaid = st?.Value<bool?>("in_raid") ?? false;
                sys.IsHeadless = sysObj?.Value<bool?>("is_headless") ?? false;
                sys.EftVersion = sysObj?.Value<string>("app_version") ?? string.Empty;
                sys.UnityVersion = sysObj?.Value<string>("unity_version") ?? string.Empty;
                sys.TelemetryVersion = st?.Value<string>("version") ?? string.Empty;
                sys.OsVersion = sysObj?.Value<string>("os") ?? string.Empty;
                sys.WineProton = sysObj?.Value<string>("wine_proton") ?? string.Empty;
                sys.Cpu = sysObj?.Value<string>("cpu") ?? string.Empty;
                sys.CpuLogicalCores = sysObj?.Value<int?>("cpu_cores") ?? 0;
                sys.ActiveLogicalCores = affObj?.Value<int?>("active_logical_cores") ?? sys.CpuLogicalCores;
                sys.ProcessAffinityMask = affObj?.Value<string>("process_mask_hex") ?? string.Empty;
                sys.OnlyPhysicalCoresSetting = affObj?.Value<bool?>("eft_only_physical_cores_setting")
                    ?? eftGame?.Value<bool?>("set_affinity_to_logical_cores");
                sys.AutoEmptyWorkingSet = eftGame?.Value<bool?>("auto_empty_working_set");
                sys.Gpu = sysObj?.Value<string>("gpu") ?? string.Empty;
                sys.GpuVramMb = sysObj?.Value<int?>("gpu_vram_mb") ?? 0;
                sys.GpuApi = sysObj?.Value<string>("gpu_api") ?? string.Empty;
                sys.SystemRamMb = sysObj?.Value<int?>("system_ram_mb") ?? 0;
                if (dispObj != null)
                {
                    int w = dispObj.Value<int?>("width") ?? 0;
                    int h = dispObj.Value<int?>("height") ?? 0;
                    if (w > 0 && h > 0) sys.DisplayResolution = $"{w}x{h}";
                }
                if (eftGfx != null && eftGfx.Value<bool?>("disable_game_fps_limit") != true)
                    sys.FpsLimit = eftGfx.Value<int?>("game_fps_limit");

                if (srvMods?.Value<bool?>("found") == true)
                {
                    sys.ServerModsCount = srvMods.Value<int?>("count");
                    if (srvMods["mods"] is JArray smArr)
                    {
                        foreach (var sm in smArr.OfType<JObject>())
                        {
                            serverMods.Add(new ModEntryDto
                            {
                                Guid = sm.Value<string>("name") ?? string.Empty,
                                Name = sm.Value<string>("name") ?? string.Empty,
                                Version = sm.Value<string>("version") ?? string.Empty
                            });
                        }
                    }
                }

                if (memObj != null)
                {
                    summary.Memory.ProcessPrivateMb = memObj.Value<double?>("process_private_mb");
                    summary.Memory.ProcessWorkingSetMb = memObj.Value<double?>("process_working_set_mb");
                    summary.Memory.MonoUsedMb = memObj.Value<double?>("mono_used_mb");
                    summary.Memory.CommitChargeMb = memObj.Value<double?>("commit_charge_mb");
                    summary.Memory.CommitLimitMb = memObj.Value<double?>("commit_limit_mb");
                    summary.Memory.DxgiLocalMb = memObj.Value<double?>("dxgi_vram_usage_mb");
                    summary.Memory.DxgiBudgetMb = memObj.Value<double?>("dxgi_vram_budget_mb");
                    summary.Memory.DxgiNonlocalMb = memObj.Value<double?>("dxgi_vram_nonlocal_usage_mb");
                    summary.Memory.GcMode = memObj.Value<string>("gc_mode") ?? string.Empty;
                }
            }
            catch { }
        }

        // 2. Frames + Universal Signal Analysis
        if (frames != null && frames.Length > 0)
        {
            var rows = ConvertFrames(frames);
            summary.Frames = SignalAnalyzer.SummarizeFrames(rows, sys.FpsLimit);
            summary.StepTransitions = SignalAnalyzer.DetectStageStepChanges(rows);
            summary.PeriodicWaves = SignalAnalyzer.DetectPeriodicCadence(rows);
            summary.PeriodicSpikes = SignalAnalyzer.DetectPeriodicSpikeChains(rows);
            summary.TopSpikes = SignalAnalyzer.ExtractTopSpikes(rows, 10);
            SignalAnalyzer.DownsampleChartSeries(rows, 600, out var t, out var dt, out var up, out var pl);
            summary.ChartTimeS = t;
            summary.ChartDtMs = dt;
            summary.ChartUpdateMs = up;
            summary.ChartPostlateMs = pl;
        }

        // 3. Domain Snapshots
        PopulateFromSnapshots(summary, serializedByKey);

        // 4. Universal Known-Issues & Hazard Evaluation
        KnownIssuesEngine.EvaluateInto(summary, GetCatalog(), serverMods);
        summary.Findings.Sort((a, b) =>
        {
            int c = FindingSeverity.Rank(a.Severity).CompareTo(FindingSeverity.Rank(b.Severity));
            return c != 0 ? c : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        });

        return summary;
    }

    internal static string RenderSummaryMarkdown(BundleSummary summary)
        => SummaryMarkdownRenderer.Render(summary);

    internal static string RenderReportHtml(BundleSummary summary, bool scrub, ScrubContext scrubCtx)
    {
        string rawJson = System.Text.Json.JsonSerializer.Serialize(
            summary ?? new BundleSummary(),
            OdtTelemetry.Shared.Serialization.TelemetryCompactJsonContext.Default.BundleSummary);
        string safeJson = scrub ? PrivacyScrubber.ScrubText(rawJson, scrubCtx, isJson: true) : rawJson;
        return ReportHtmlRenderer.RenderFromJson(safeJson);
    }

    /// <summary>
    /// Automatically packages a shareable CrashReport-&lt;ts&gt;.zip on startup whenever a prior-session
    /// dirty blackbox (`blackbox.bin.prev`) or unbundled `crash_raw.json` is detected.
    /// </summary>
    internal static string PackagePriorCrashReport(
        string pluginDir,
        string capturesDir,
        string gameRootPath,
        string playerPrevLogPath,
        string bepInExLogPath,
        string priorBlackboxJson,
        string crashRawPath,
        ScrubContext scrubCtx,
        bool scrubZip)
    {
        try
        {
            bool hasCrashRaw = !string.IsNullOrWhiteSpace(crashRawPath) && File.Exists(crashRawPath);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            string reportName = hasCrashRaw ? $"CrashReport-{stamp}" : $"UncleanExit-{stamp}";
            string reportDir = Path.Combine(capturesDir, reportName);
            Directory.CreateDirectory(reportDir);

            var summary = new BundleSummary
            {
                SchemaVersion = TelemetrySchema.CurrentVersion,
                SourceKind = "crash",
                PreviousSessionNote = hasCrashRaw
                    ? "Auto-packaged prior crash report from native crash handler."
                    : "Auto-packaged prior unclean exit report from blackbox (no native crash dump; e.g. Alt+F4 or process kill)."
            };
            summary.System.CaptureId = reportName;
            summary.System.CapturedUtc = DateTime.UtcNow.ToString("O");
            summary.System.TelemetryVersion = ModInfo.DisplayVersion;

            string bbScreen = string.Empty;
            bool bbInRaid = false;
            bool bbIsLoading = false;
            long bbLastFrame = 0;
            if (!string.IsNullOrWhiteSpace(priorBlackboxJson))
            {
                File.WriteAllText(Path.Combine(reportDir, "blackbox.json"), priorBlackboxJson, Utf8NoBom);
                try
                {
                    var bb = JObject.Parse(priorBlackboxJson);
                    summary.System.WineProton = bb.Value<string>("wine_proton") ?? string.Empty;
                    bbScreen = bb.Value<string>("screen_type") ?? string.Empty;
                    bbInRaid = bb.Value<bool?>("in_raid") ?? false;
                    bbIsLoading = bb.Value<bool?>("is_loading") ?? false;
                    bbLastFrame = bb.Value<long?>("last_frame") ?? 0;
                    if (summary.Crash == null)
                        summary.Crash = new CrashRawRecord();
                    summary.Crash.Phase = bb.Value<string>("phase") ?? string.Empty;
                    summary.Crash.ActivePlugin = bb.Value<string>("active_plugin") ?? string.Empty;
                    summary.Crash.WineProton = summary.System.WineProton;
                    if (bb["breadcrumbs"] is JArray bc)
                    {
                        foreach (var item in bc)
                            summary.Crash.BlackBoxBreadcrumbs.Add(item?.ToString() ?? string.Empty);
                    }
                }
                catch { }
            }

            if (hasCrashRaw)
            {
                string rawCrashText = File.ReadAllText(crashRawPath, Encoding.UTF8);
                File.WriteAllText(Path.Combine(reportDir, "crash_raw.json"), rawCrashText, Utf8NoBom);
                try
                {
                    var parsed = JsonConvert.DeserializeObject<CrashRawRecord>(rawCrashText, SnakeCompactSettings);
                    if (parsed != null)
                    {
                        if (summary.Crash != null && (parsed.BlackBoxBreadcrumbs == null || parsed.BlackBoxBreadcrumbs.Count == 0))
                            parsed.BlackBoxBreadcrumbs = summary.Crash.BlackBoxBreadcrumbs;
                        summary.Crash = parsed;
                        if (string.IsNullOrEmpty(summary.System.WineProton))
                            summary.System.WineProton = parsed.WineProton ?? string.Empty;
                    }
                }
                catch { }

                // Rename source crash_raw.json so it is not re-packaged on subsequent launches.
                try
                {
                    string packagedPath = crashRawPath + ".packaged";
                    if (File.Exists(packagedPath)) File.Delete(packagedPath);
                    File.Move(crashRawPath, packagedPath);
                }
                catch { }
            }

            if (summary.Crash != null)
            {
                if (hasCrashRaw)
                {
                    string excCode = string.IsNullOrEmpty(summary.Crash.ExceptionCodeHex) ? "UNCLEAN_EXIT" : summary.Crash.ExceptionCodeHex;
                    string topFrame = summary.Crash.Stack != null && summary.Crash.Stack.Count > 0
                        ? $"{summary.Crash.Stack[0].Module}+{summary.Crash.Stack[0].RvaHex}"
                        : summary.Crash.RipRegionKind;
                    summary.Findings.Add(new Finding
                    {
                        Id = "PRIOR_SESSION_CRASH",
                        Severity = FindingSeverity.Critical,
                        Category = "crash",
                        Domain = "crash",
                        Title = $"Prior session terminated abnormally ({excCode})",
                        Detail = $"Phase={summary.Crash.Phase}, ActivePlugin={summary.Crash.ActivePlugin}, Top={topFrame}, Fault={summary.Crash.FaultAddressHex} ({summary.Crash.AccessKind}).",
                        Recommendation = "Run `telem crash` on this zip on a machine with PDB symbols (`C:\\symbols`) for full native symbolization and disassembly, or share the zip."
                    });
                }
                else
                {
                    summary.Findings.Add(new Finding
                    {
                        Id = "PRIOR_SESSION_UNCLEAN_EXIT",
                        Severity = FindingSeverity.Medium,
                        Category = "crash",
                        Domain = "crash",
                        Title = "Prior session ended uncleanly (no native crash dump)",
                        Detail = $"Phase={summary.Crash.Phase}, Screen={bbScreen}, InRaid={bbInRaid}, IsLoading={bbIsLoading}, LastFrame={bbLastFrame}, ActivePlugin={summary.Crash.ActivePlugin}.",
                        Recommendation = "Normal if you closed the game with Alt+F4 or Task Manager; otherwise run `telem crash` on this zip or inspect `logs/Player-prev.log`."
                    });
                }
            }

            string logsDir = Path.Combine(reportDir, "logs");
            Directory.CreateDirectory(logsDir);
            if (!string.IsNullOrWhiteSpace(playerPrevLogPath) && File.Exists(playerPrevLogPath))
                ReplaySnapshotBundler.CopyLogFileSafe(playerPrevLogPath, Path.Combine(logsDir, "Player-prev.log"), "unity_player_prev_log", 2L * 1024L * 1024L, out _);
            if (!string.IsNullOrWhiteSpace(bepInExLogPath) && File.Exists(bepInExLogPath))
                ReplaySnapshotBundler.CopyLogFileSafe(bepInExLogPath, Path.Combine(logsDir, "LogOutput.log"), "bepinex_log", 2L * 1024L * 1024L, out _);
            ReplaySnapshotBundler.HarvestTushonkaLogs(
                gameRootPath,
                !string.IsNullOrWhiteSpace(bepInExLogPath) ? Path.GetDirectoryName(bepInExLogPath) : null,
                logsDir,
                copied: null);

            string summaryMd = RenderSummaryMarkdown(summary);
            File.WriteAllText(Path.Combine(reportDir, "SUMMARY.md"), summaryMd, Utf8NoBom);
            string reportHtml = RenderReportHtml(summary, scrubZip, scrubCtx);
            File.WriteAllText(Path.Combine(reportDir, "REPORT.html"), reportHtml, Utf8NoBom);

            var dummyHandle = new CaptureHandle
            {
                Id = reportName,
                Directory = reportDir,
                ArchivePath = Path.Combine(capturesDir, reportName + ".zip"),
                ArchiveIncluded = true
            };
            ReplaySnapshotBundler.CreateReplayZipArchive(dummyHandle, scrubZip, scrubCtx);
            return dummyHandle.ArchivePath;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed packaging prior crash report: {ex.Message}");
            return null;
        }
    }

    private static List<FrameRow> ConvertFrames(FrameSample[] frames)
    {
        var list = new List<FrameRow>(frames.Length);
        for (int i = 0; i < frames.Length; i++)
        {
            ref readonly var f = ref frames[i];
            list.Add(new FrameRow
            {
                QpcTicks = f.QpcTicks,
                Frame = f.Frame,
                TimeS = f.TimeSec,
                PhaseIdx = f.PhaseIdx,
                IsSettle = f.IsSettle,
                DtMs = f.DtMs,
                MainThreadMs = f.MainThreadMs,
                DrawCalls = f.DrawCalls,
                Setpass = f.SetPass,
                ShadowCasters = f.ShadowCasters,
                Batches = f.Batches,
                SkinnedMeshes = f.SkinnedMeshes,
                CamCount = f.CamCount,
                MainTotalMs = f.MainTotalMs,
                MainCullMs = f.MainCullMs,
                MainDrawMs = f.MainDrawMs,
                OpticTotalMs = f.OpticTotalMs,
                OpticCullMs = f.OpticCullMs,
                OpticDrawMs = f.OpticDrawMs,
                OtherCamsMs = f.OtherCamsMs,
                StageEarlyMs = f.StageEarlyMs,
                StageFixedMs = f.StageFixedMs,
                StageUpdateMs = f.StageUpdateMs,
                StagePrelateMs = f.StagePreLateMs,
                StagePostlateMs = f.StagePostLateMs,
                GcGen0Delta = f.GcGen0Delta,
                MonoHeapMb = f.MonoHeapMb,
                GcMode = f.GcModeEnabled,
                IsScoped = f.IsScoped,
                CamTurnDeg = f.CamTurnDeg,
                PosX = f.PosX,
                PosY = f.PosY,
                PosZ = f.PosZ,
                Yaw = f.Yaw,
                Pitch = f.Pitch,
                SunAlt = f.SunAltDeg,
                Clouds = f.Clouds,
                Fog = f.Fog,
                Rain = f.Rain,
                SunIntensity = f.SunIntensity,
                SunShadows = f.SunShadowsMode,
                ShadowCascades = f.ShadowCascades,
                ShadowDist = f.ShadowDist,
                LodBias = f.LodBias,
                Indoor = f.Indoor,
                BotsAlive = f.BotsAlive,
                BotsActive = f.BotsActive,
                BotsCombat = f.BotsCombat,
                BotsVisible = f.BotsVisible,
                Bots30m = f.BotsWithin30m,
                Bots80m = f.BotsWithin80m,
                BotsLoading = f.BotsLoading,
                BotsDelayed = f.BotsDelayed,
                RagdollsActive = f.RagdollsActive,
                AnimatorsActive = f.AnimatorsActive,
                SmoothieLodSkipped = f.SmoothieLodSkipped,
                DistantShadowRem = f.DistantShadowRemaining,
                RenderThreadMs = f.RenderThreadMs,
                StagePresentWaitMs = f.StagePresentWaitMs,
                VramLocalMb = f.VramLocalMb,
                VramNonlocalMb = f.VramNonlocalMb,
                VramBudgetMb = f.VramBudgetMb,
                GpuUtilPct = f.GpuUtilPct,
                GpuClockMhz = f.GpuClockMhz,
                GpuTempC = f.GpuTempC,
                GpuThrottleMask = f.GpuThrottleMask,
                PhysicsBodies = f.PhysicsBodies,
                PhysicsSimActive = f.PhysicsSimActive,
                BotsDormant = f.BotsDormant,
                FirstChanceExcRate = f.FirstChanceExcRate
            });
        }
        return list;
    }

    private static void PopulateFromSnapshots(BundleSummary summary, Dictionary<string, string> serializedByKey)
    {
        if (serializedByKey == null) return;

        bool TryGet(string key, out JObject obj)
        {
            obj = null;
            if (!serializedByKey.TryGetValue(key, out string raw) || string.IsNullOrEmpty(raw)) return false;
            try { obj = JObject.Parse(raw); return obj != null; } catch { return false; }
        }

        // mods.json
        if (TryGet("mods", out var modsObj))
        {
            try
            {
                if (modsObj["mods"] is JArray arr)
                {
                    summary.System.ClientModsCount = arr.Count;
                    foreach (var m in arr.OfType<JObject>())
                    {
                        summary.Mods.Add(new ModEntryDto
                        {
                            Guid = m.Value<string>("guid") ?? string.Empty,
                            Name = m.Value<string>("name") ?? string.Empty,
                            Version = m.Value<string>("version") ?? string.Empty,
                            ProductVersion = m.Value<string>("product_version") ?? string.Empty,
                            AssemblyName = m.Value<string>("assembly_name") ?? string.Empty,
                            Enabled = m.Value<bool?>("enabled") ?? true
                        });
                    }
                }
                var seenHookNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddHook(string dllName, string ver)
                {
                    if (string.IsNullOrWhiteSpace(dllName) || !seenHookNames.Add(dllName)) return;
                    summary.System.NativeHooks.Add(!string.IsNullOrWhiteSpace(ver) ? $"{dllName} ({ver})" : dllName);
                }
                if (modsObj["native_hooks"] is JObject nh)
                {
                    if (nh["root_proxy_dlls"] is JArray rpd)
                    {
                        foreach (var x in rpd.OfType<JObject>())
                            AddHook(x.Value<string>("name"), x.Value<string>("product_version") ?? x.Value<string>("file_version"));
                    }
                    if (nh["injected_overlays"] is JArray ov)
                    {
                        foreach (var x in ov) AddHook(x?.ToString(), null);
                    }
                }
                if (modsObj["root_graphics_dlls"] is JArray rgd)
                {
                    foreach (var x in rgd)
                    {
                        if (x is JObject xo) AddHook(xo.Value<string>("name"), xo.Value<string>("product_version") ?? xo.Value<string>("file_version"));
                        else AddHook(x?.ToString(), null);
                    }
                }
                if (modsObj["install_hygiene"] is JObject hyObj && hyObj["warnings"] is JArray hyw)
                {
                    foreach (var w in hyw)
                    {
                        string ws = w?.ToString();
                        if (!string.IsNullOrEmpty(ws))
                            summary.Findings.Add(new Finding
                            {
                                Id = "INSTALL_HYGIENE_" + ws.Split(':')[0],
                                Severity = FindingSeverity.Medium,
                                Category = "hygiene",
                                Domain = "mods",
                                Title = $"Install hygiene warning: {ws}",
                                Recommendation = "Resolve duplicate DLLs or non-standard install path before troubleshooting mod conflicts."
                            });
                    }
                }
            }
            catch { }
        }

        // configs.json (or configs_changed.json)
        if (TryGet("configs", out var cfgObj) || TryGet("configs_changed", out cfgObj))
        {
            if (cfgObj["entries"] is JArray arr)
            {
                foreach (var c in arr.OfType<JObject>())
                {
                    string sec = c.Value<string>("section") ?? string.Empty;
                    string key = c.Value<string>("key") ?? string.Empty;
                    string rawVal = c["value"]?.ToString() ?? string.Empty;
                    string rawDef = c["default_value"]?.ToString() ?? string.Empty;
                    if (PrivacyScrubber.IsSensitiveConfigKey(sec, key))
                    {
                        rawVal = PrivacyScrubber.ScrubConfigValue(sec, key, rawVal);
                        rawDef = PrivacyScrubber.ScrubConfigValue(sec, key, rawDef);
                    }
                    summary.Configs.Add(new ConfigEntryDto
                    {
                        Guid = c.Value<string>("guid") ?? string.Empty,
                        PluginName = c.Value<string>("plugin_name") ?? string.Empty,
                        Section = sec,
                        Key = key,
                        Value = rawVal,
                        DefaultValue = rawDef,
                        IsDefault = c.Value<bool?>("is_default") ?? !(c.Value<bool?>("changed") ?? false)
                    });
                }
            }
        }

        // errors.json
        if (TryGet("errors", out var errObj))
        {
            try
            {
                summary.TotalErrors = errObj.Value<long?>("total_errors") ?? 0;
                long realCnt = 0, noiseCnt = 0;
                if (errObj["errors"] is JArray arr)
                {
                    foreach (var e in arr.OfType<JObject>())
                    {
                        long c = e.Value<long?>("count") ?? 1;
                        bool isNoise = e.Value<bool?>("is_noise") ?? false;
                        if (isNoise) noiseCnt += c; else realCnt += c;
                        if (summary.TopErrors.Count < 200)
                        {
                            var dto = new ErrorSummaryItemDto
                            {
                                Count = c,
                                Source = e.Value<string>("source") ?? string.Empty,
                                AttributedAssembly = e.Value<string>("attributed_assembly") ?? string.Empty,
                                TopFrame = e.Value<string>("top_mod_frame") ?? string.Empty,
                                KillsCoroutine = e.Value<bool?>("kills_coroutine") ?? false,
                                CoroutineMethod = e.Value<string>("coroutine_method") ?? string.Empty,
                                IsNoise = isNoise,
                                FirstFrame = e.Value<int?>("first_frame") ?? 0,
                                LastFrame = e.Value<int?>("last_frame") ?? 0,
                                Message = e.Value<string>("sample_message") ?? e.Value<string>("type_or_prefix") ?? string.Empty,
                                SampleStack = e.Value<string>("sample_stack") ?? string.Empty
                            };
                            if (e["throwing_frame_patchers"] is JArray tp)
                                foreach (var tpItem in tp) if (tpItem != null) dto.ThrowingPatchers.Add(tpItem.ToString());
                            else if (e["harmony_patchers"] is JArray hp)
                                foreach (var hpItem in hp) if (hpItem != null) dto.ThrowingPatchers.Add(hpItem.ToString());
                            if (e["ancestor_dmd_patchers"] is JArray ap)
                            {
                                foreach (var a in ap.OfType<JObject>())
                                {
                                    var ad = new AncestorDmdDto
                                    {
                                        Method = a.Value<string>("method") ?? string.Empty,
                                        Depth = a.Value<int?>("depth") ?? 0
                                    };
                                    if (a["owners"] is JArray ao)
                                        foreach (var o in ao) if (o != null) ad.Owners.Add(o.ToString());
                                    dto.AncestorDmds.Add(ad);
                                }
                            }
                            summary.TopErrors.Add(dto);
                        }
                    }
                }
                summary.RealErrors = realCnt;
                summary.NoiseErrors = noiseCnt;
                summary.TopErrors.Sort((a, b) =>
                {
                    int c1 = b.KillsCoroutine.CompareTo(a.KillsCoroutine);
                    if (c1 != 0) return c1;
                    int c2 = a.IsNoise.CompareTo(b.IsNoise);
                    if (c2 != 0) return c2;
                    return b.Count.CompareTo(a.Count);
                });
            }
            catch { }
        }

        // memory.json
        if (TryGet("memory", out var memSnap))
        {
            try
            {
                if (memSnap["asset_bundles"] is JObject ab)
                    summary.Memory.AssetBundlesLoaded = ab.Value<int?>("loaded_count");
                if (memSnap["objects_factory"] is JObject ofObj)
                {
                    summary.Memory.ObjectsFactoryPoolsTotal = ofObj.Value<int?>("total_pools") ?? ofObj.Value<int?>("pools_total");
                    summary.Memory.ObjectsFactoryStaleCrossRaid = ofObj.Value<int?>("stale_cross_raid_total") ?? ofObj.Value<int?>("stale_cross_raid_count");
                    summary.Memory.ObjectsFactoryZombies = ofObj.Value<int?>("zombie_total");
                }
                if (memSnap["physics_simulation"] is JObject psObj)
                    summary.Memory.ActiveClothCount = psObj.Value<int?>("active_cloth_count");
                else if (memSnap["physics_and_cloth"] is JObject pc)
                    summary.Memory.ActiveClothCount = pc.Value<int?>("active_cloth_count");

                if (memSnap["enginefixes_health"] is JObject ef && ef.Value<bool?>("loaded") == true)
                {
                    string ver = ef.Value<string>("version") ?? "?";
                    bool disAll = ef.Value<bool?>("disabled_all") ?? (ef.Value<bool?>("master_enabled") == false);
                    int caves = ef.Value<int?>("active_cave_count") ?? 0;
                    int failed = ef.Value<int?>("failed_count") ?? (ef["failed_toggles"] as JArray)?.Count ?? 0;
                    int? natActive = ef.Value<int?>("native_active");
                    int? natTotal = ef.Value<int?>("native_total");
                    summary.System.EngineFixesDisabledAll = disAll;
                    summary.System.EngineFixesBanner = disAll
                        ? $"v{ver} (**MASTER DISABLED / DISABLE-ALL**)"
                        : (natActive.HasValue && natTotal.HasValue
                            ? $"v{ver} (native={natActive.Value}/{natTotal.Value}, caves={caves}, failed={failed})"
                            : $"v{ver} (caves={caves}, failed_toggles={failed})");
                }

                AddDomainAnomalies(summary, "memory", memSnap["anomalies"] as JArray);
            }
            catch { }
        }

        // enginefixes.json (SPT 5.0 TelemetryBus contributor snapshot, takes precedence over legacy 4.1 reflection)
        if (TryGet("enginefixes", out var efSnap) || TryGet("ext_enginefixes", out efSnap))
        {
            try
            {
                string ver = efSnap.Value<string>("version") ?? "?";
                bool disAll = efSnap.Value<bool?>("master_enabled") == false || efSnap.Value<bool?>("disabled_all") == true;
                JObject natObj = efSnap["native"] as JObject;
                JObject natCounts = natObj?["counts"] as JObject;
                JObject sysObj = efSnap["systems"] as JObject;
                int? active = natCounts?.Value<int?>("active");
                int? total = natCounts?.Value<int?>("total");
                int caves = natCounts?.Value<int?>("caves") ?? 0;
                int failed = (natCounts?.Value<int?>("failed") ?? 0) + (sysObj?.Value<int?>("faulted") ?? 0);
                summary.System.EngineFixesDisabledAll = disAll;
                summary.System.EngineFixesBanner = disAll
                    ? $"v{ver} (**MASTER DISABLED = OFF**)"
                    : (active.HasValue && total.HasValue
                        ? $"v{ver} (native={active.Value}/{total.Value}, caves={caves}, failed={failed})"
                        : $"v{ver} (caves={caves}, failed={failed})");
            }
            catch { }
        }

        // mipstreaming.json
        if (TryGet("mipstreaming", out var mipObj))
        {
            try
            {
                if (mipObj["unity"] is JObject mu)
                {
                    summary.Memory.MipBudgetMb = mu.Value<double?>("budget_mb");
                    summary.Memory.MipUploadRate10s = mu.Value<double?>("upload_rate_10s_per_sec")
                        ?? mu.Value<double?>("upload_rate_per_sec");
                    summary.Memory.MipUploadsTotal = mu.Value<ulong?>("streaming_mipmap_upload_count");
                }
                if (mipObj["memory"] is JObject mm)
                {
                    summary.Memory.MipBudgetMb ??= mm.Value<double?>("budget_mb");
                    summary.Memory.MipDesiredMb = mm.Value<double?>("desired_texture_mb") ?? mm.Value<double?>("desired_mb");
                    summary.Memory.MipCurrentMb = mm.Value<double?>("current_texture_mb") ?? mm.Value<double?>("current_mb");
                    summary.Memory.MipDormantNonstreamMb = mm.Value<double?>("dormant_nonstream_mb");
                    summary.Memory.MipUploadRate10s ??= mm.Value<double?>("upload_rate_10s_per_sec") ?? mm.Value<double?>("upload_rate_per_sec");
                    summary.Memory.MipUploadsTotal ??= mm.Value<ulong?>("upload_count");
                }
                AddDomainAnomalies(summary, "mipstreaming", mipObj["anomalies"] as JArray);
            }
            catch { }
        }

        // scene.json, culling.json, bots.json, leaks.json
        if (TryGet("scene", out var sceneObj))
        {
            try
            {
                if (sceneObj["render_textures"] is JObject rtObj)
                {
                    var dg = rtObj["duplicate_groups"] as JArray ?? rtObj["duplicate_render_textures"] as JArray;
                    if (dg != null) summary.Memory.DuplicateRtGroups = dg.Count;
                }
                AddDomainAnomalies(summary, "scene", sceneObj["anomalies"] as JArray);
            }
            catch { }
        }
        if (TryGet("culling", out var cullObj))
            try { AddDomainAnomalies(summary, "culling", cullObj["anomalies"] as JArray); } catch { }
        if (TryGet("bots", out var botsObj))
            try { AddDomainAnomalies(summary, "bots", botsObj["anomalies"] as JArray); } catch { }
        if (TryGet("leaks", out var leaksObj))
            try
            {
                if (leaksObj["last_scan"] is JObject lsObj)
                    AddDomainAnomalies(summary, "leaks", lsObj["anomalies"] as JArray);
            }
            catch { }

        // hangs.json
        if (TryGet("hangs", out var hangsObj))
        {
            try
            {
                long freezes = hangsObj.Value<long?>("total_freezes") ?? 0;
                long loadStalls = 0;
                long gpHitches = 0;
                long loadHitches = 0;
                if (hangsObj["events"] is JArray evArr)
                {
                    long gpFreezes = 0;
                    foreach (var ev in evArr.OfType<JObject>())
                    {
                        string kind = ev.Value<string>("kind") ?? string.Empty;
                        string ctx = ev.Value<string>("context") ?? string.Empty;
                        string screen = ev.Value<string>("screen_type") ?? string.Empty;
                        bool nonGameplay = DiagHeuristics.IsNonGameplayHangContext(ctx, screen);
                        if (string.Equals(kind, "freeze", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(kind, "hang", StringComparison.OrdinalIgnoreCase))
                        {
                            if (nonGameplay) loadStalls++;
                            else gpFreezes++;
                        }
                        else if (string.Equals(kind, "hitch", StringComparison.OrdinalIgnoreCase))
                        {
                            if (nonGameplay) loadHitches++;
                            else gpHitches++;
                        }
                    }
                    if (gpFreezes + loadStalls > 0) freezes = gpFreezes;
                }
                summary.GameplayFreezes = freezes;
                summary.LoadingStalls = loadStalls;
                summary.GameplayHitches = gpHitches;
                summary.LoadingHitches = loadHitches;
                summary.SampledHitches = hangsObj.Value<long?>("total_hitches") ?? 0;
                summary.LowFpsBursts = hangsObj.Value<long?>("total_bursts") ?? 0;
                if (hangsObj["mod_cpu_summary"] is JObject mcsObj && mcsObj["by_plugin"] is JArray byPlug)
                {
                    foreach (var p in byPlug.OfType<JObject>().Take(16))
                    {
                        summary.ModCpuSummary.Add(new ModCpuAttributionDto
                        {
                            Guid = p.Value<string>("guid") ?? string.Empty,
                            Name = p.Value<string>("name") ?? p.Value<string>("guid") ?? string.Empty,
                            MainInclusivePct = p.Value<double?>("main_inclusive_pct") ?? 0,
                            MainSelfPct = p.Value<double?>("main_self_pct") ?? 0,
                            WorkerInclusivePct = p.Value<double?>("worker_inclusive_pct") ?? 0
                        });
                    }
                }
            }
            catch { }
        }

        // harmony.json
        if (TryGet("harmony", out var harmObj))
        {
            try
            {
                if (harmObj["subsystem_suspects"] is JArray subs)
                {
                    foreach (var s in subs.OfType<JObject>())
                    {
                        var dto = new SubsystemSuspectsDto
                        {
                            Subsystem = s.Value<string>("subsystem") ?? string.Empty,
                            PatchedMethodCount = s.Value<int?>("patched_method_count") ?? 0,
                            SameMethodCollisions = s.Value<int?>("same_method_collisions") ?? 0,
                            SameTypeOverlaps = s.Value<int?>("same_type_overlaps") ?? 0
                        };
                        if (s["mods"] is JArray ma) foreach (var x in ma) if (x != null) dto.Mods.Add(x.ToString());
                        if (s["api_touches"] is JArray aa) foreach (var x in aa) if (x != null) dto.ApiTouches.Add(x.ToString());
                        summary.SubsystemSuspects.Add(dto);
                    }
                    summary.SubsystemSuspects.Sort((a, b) =>
                    {
                        int ao = string.Equals(a.Subsystem, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                        int bo = string.Equals(b.Subsystem, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                        if (ao != bo) return ao.CompareTo(bo);
                        int sa = a.SameMethodCollisions * 10 + a.SameTypeOverlaps * 3 + a.Mods.Count;
                        int sb2 = b.SameMethodCollisions * 10 + b.SameTypeOverlaps * 3 + b.Mods.Count;
                        return sb2.CompareTo(sa);
                    });
                }
                if (harmObj["collisions"] is JArray cols)
                {
                    var colList = new List<HarmonyCollisionSummaryDto>();
                    foreach (var c in cols.OfType<JObject>())
                    {
                        string tgt = c.Value<string>("target") ?? string.Empty;
                        string sub = c.Value<string>("subsystem");
                        if (string.IsNullOrEmpty(sub))
                        {
                            int colon = tgt.IndexOf(':');
                            string body = colon >= 0 ? tgt.Substring(colon + 1) : tgt;
                            int paren = body.IndexOf('(');
                            if (paren >= 0) body = body.Substring(0, paren);
                            int dot = body.LastIndexOf('.');
                            sub = OdtTelemetry.Shared.Analysis.DiagHeuristics.ClassifyHarmonySubsystem(dot > 0 ? body.Substring(0, dot) : body, dot > 0 ? body.Substring(dot + 1) : string.Empty);
                        }
                        var dto = new HarmonyCollisionSummaryDto
                        {
                            Kind = "same_method",
                            Target = tgt,
                            Subsystem = sub
                        };
                        if (c["owners"] is JArray oa) foreach (var x in oa) if (x != null) dto.Owners.Add(x.ToString());
                        if (c["risk_flags"] is JArray ra) foreach (var x in ra) if (x != null) dto.RiskFlags.Add(x.ToString());
                        colList.Add(dto);
                    }
                    colList.Sort((a, b) =>
                    {
                        int r = b.RiskFlags.Count.CompareTo(a.RiskFlags.Count);
                        if (r != 0) return r;
                        return b.Owners.Count.CompareTo(a.Owners.Count);
                    });
                    summary.HarmonyCollisions.AddRange(colList.Take(200));
                }
                if (harmObj["same_type_overlaps"] is JArray sto)
                {
                    foreach (var c in sto.OfType<JObject>().Take(100))
                    {
                        var dto = new HarmonyCollisionSummaryDto
                        {
                            Kind = "same_type",
                            Target = c.Value<string>("declaring_type") ?? c.Value<string>("type") ?? string.Empty,
                            Subsystem = c.Value<string>("subsystem") ?? string.Empty
                        };
                        if (c["owners"] is JArray oa) foreach (var x in oa) if (x != null) dto.Owners.Add(x.ToString());
                        summary.HarmonyCollisions.Add(dto);
                    }
                }

                // SPT 5.0 IL2CPP patch health (ModulePatch.Missing, SharedBodyGuard, [InlinedInto])
                if (harmObj["module_patch_missing"] is JArray mpm)
                {
                    foreach (var x in mpm)
                    {
                        string ms = x?.ToString();
                        if (!string.IsNullOrWhiteSpace(ms)) summary.ModulePatchMissing.Add(ms);
                    }
                }
                if (harmObj["shared_body_guards"] is JArray sbg)
                {
                    summary.SharedBodyGuardActiveCount = sbg.Count;
                    int skipped = 0;
                    foreach (var g in sbg.OfType<JObject>())
                        skipped += g.Value<int?>("skipped_foreign_calls") ?? 0;
                    summary.SharedBodyGuardSkippedCalls = skipped;
                }
                summary.InlinedPatchedTargetsCount = harmObj.Value<int?>("inline_suspects_count") ?? 0;
            }
            catch { }
        }

        // il2cpp.json (SPT 5.0 CoreCLR heap, Il2CppObjectPool, ClassInjector)
        if (TryGet("il2cpp", out var ilObj))
        {
            try
            {
                if (ilObj["coreclr_gc"] is JObject clr)
                    summary.Memory.CoreClrHeapMb = clr.Value<double?>("total_memory_mb") ?? summary.Memory.CoreClrHeapMb;
                if (ilObj["object_pool"] is JObject pool)
                {
                    int? liveCached = pool.Value<int?>("live_cached_entries");
                    int? liveDisplaced = pool.Value<int?>("live_displaced_entries");
                    if (liveCached.HasValue || liveDisplaced.HasValue)
                        summary.Memory.Il2CppPoolLive = (liveCached ?? 0) + (liveDisplaced ?? 0);
                    if (liveDisplaced.HasValue)
                        summary.Memory.Il2CppPoolDisplaced = liveDisplaced.Value;
                }
                if (ilObj["class_injector"] is JObject ci)
                {
                    int? inj = ci.Value<int?>("injected_types_count");
                    if (inj.HasValue && inj.Value >= 0) summary.Memory.ClassInjectorCount = inj.Value;
                }
            }
            catch { }
        }

        // session_raids.json
        if (TryGet("session_raids", out var srObj) && srObj["raids"] is JArray raidsArr)
        {
            foreach (var r in raidsArr.OfType<JObject>())
            {
                var endObj = r["end"] as JObject;
                summary.SessionRaids.Add(new RaidLedgerRowDto
                {
                    RaidIndex = r.Value<int?>("raid_index") ?? 0,
                    Map = r.Value<string>("map") ?? string.Empty,
                    DurationSec = r.Value<double?>("duration_sec"),
                    LoadSec = r.Value<double?>("load_sec"),
                    UnloadSec = r.Value<double?>("exfil_unload_sec") ?? r.Value<double?>("unload_sec"),
                    EndPrivateMb = r.Value<double?>("end_private_mb") ?? endObj?.Value<double?>("process_private_mb"),
                    EndMonoMb = r.Value<double?>("end_mono_heap_mb") ?? endObj?.Value<double?>("mono_used_mb"),
                    EndNonstreamTexMb = r.Value<double?>("end_non_streaming_mb") ?? endObj?.Value<double?>("non_streaming_tex_mb"),
                    EndBundles = r.Value<int?>("end_bundle_count") ?? endObj?.Value<int?>("bundle_count"),
                    EndPools = r.Value<int?>("end_pools_count") ?? endObj?.Value<int?>("pools_count"),
                    EndDontDestroyPools = r.Value<int?>("end_dont_destroy_pools_count") ?? endObj?.Value<int?>("dont_destroy_pools_count"),
                    EndDxgiLocalMb = r.Value<double?>("end_dxgi_local_mb") ?? endObj?.Value<double?>("dxgi_local_mb"),
                    EndDxgiNonlocalMb = r.Value<double?>("end_dxgi_nonlocal_mb") ?? endObj?.Value<double?>("dxgi_nonlocal_mb"),
                    MipUploadsDelta = r.Value<ulong?>("mip_uploads_delta")
                });
            }
        }
    }

    private static void AddDomainAnomalies(BundleSummary summary, string domain, JArray arr)
    {
        if (arr == null) return;
        foreach (var item in arr)
        {
            string raw = item?.ToString();
            if (string.IsNullOrEmpty(raw)) continue;
            string code = raw.Split(':')[0].Trim();
            string sev = (code.Contains("UNION_CRASH") || code.Contains("COROUTINE_DEAD") || code.Contains("VRAM_OVERSUBSCRIBED") || code.Contains("FAILED"))
                ? FindingSeverity.High
                : FindingSeverity.Medium;
            summary.Findings.Add(new Finding
            {
                Id = code,
                Severity = sev,
                Category = domain,
                Domain = domain,
                Title = $"{domain}: {raw}",
                Detail = $"Live anomaly reported by `{domain}` snapshot."
            });
        }
    }
}
