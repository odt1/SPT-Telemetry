using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Core;

/// <summary>
/// Builds a canonical Telemetry.Shared BundleSummary from in-process replay captures or prior-crash
/// records, runs SignalAnalyzer + KnownIssuesEngine, and renders the slim inverted-pyramid SUMMARY.md
/// and self-contained single-file interactive REPORT.html (always privacy-scrubbed before HTML embedding).
/// </summary>
internal static class BundleSummaryBuilder
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static KnownIssuesCatalog _cachedCatalog;

    private static KnownIssuesCatalog GetCatalog()
    {
        if (_cachedCatalog != null) return _cachedCatalog;
        try
        {
            _cachedCatalog = KnownIssuesEngine.LoadEmbeddedCatalog();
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
                var root = TelemetryJson.ParseObject(statusJsonText);
                var st = root.GetObject("status");
                var sysObj = root.GetObject("system");
                var memObj = sysObj.GetObject("memory");
                var affObj = sysObj.GetObject("cpu_affinity");
                var dispObj = sysObj.GetObject("display");
                var eftGfx = sysObj.GetObject("eft_graphics");
                var eftGame = sysObj.GetObject("eft_game");
                var srvMods = root.GetObject("server_mods");

                sys.Map = st.GetString("map") ?? "unknown";
                sys.InRaid = st.GetBool("in_raid") ?? false;
                sys.IsHeadless = sysObj.GetBool("is_headless") ?? false;
                sys.EftVersion = sysObj.GetString("app_version") ?? string.Empty;
                sys.UnityVersion = sysObj.GetString("unity_version") ?? string.Empty;
                sys.TelemetryVersion = st.GetString("version") ?? string.Empty;
                sys.OsVersion = sysObj.GetString("os") ?? string.Empty;
                sys.WineProton = sysObj.GetString("wine_proton") ?? string.Empty;
                sys.Cpu = sysObj.GetString("cpu") ?? string.Empty;
                sys.CpuLogicalCores = sysObj.GetInt("cpu_cores") ?? 0;
                sys.ActiveLogicalCores = affObj.GetInt("active_logical_cores") ?? sys.CpuLogicalCores;
                sys.ProcessAffinityMask = affObj.GetString("process_mask_hex") ?? string.Empty;
                sys.OnlyPhysicalCoresSetting = affObj.GetBool("eft_only_physical_cores_setting")
                    ?? eftGame.GetBool("set_affinity_to_logical_cores");
                sys.AutoEmptyWorkingSet = eftGame.GetBool("auto_empty_working_set");
                sys.Gpu = sysObj.GetString("gpu") ?? string.Empty;
                sys.GpuVramMb = sysObj.GetInt("gpu_vram_mb") ?? 0;
                sys.GpuApi = sysObj.GetString("gpu_api") ?? string.Empty;
                sys.SystemRamMb = sysObj.GetInt("system_ram_mb") ?? 0;
                if (dispObj != null)
                {
                    int w = dispObj.GetInt("width") ?? 0;
                    int h = dispObj.GetInt("height") ?? 0;
                    if (w > 0 && h > 0) sys.DisplayResolution = $"{w}x{h}";
                }
                if (eftGfx != null && eftGfx.GetBool("disable_game_fps_limit") != true)
                    sys.FpsLimit = eftGfx.GetInt("game_fps_limit");

                if (srvMods.GetBool("found") == true)
                {
                    sys.ServerModsCount = srvMods.GetInt("count");
                    if (srvMods.GetArray("mods") is JsonArray smArr)
                    {
                        foreach (var sm in smArr.OfType<JsonObject>())
                        {
                            serverMods.Add(new ModEntryDto
                            {
                                Guid = sm.GetString("name") ?? string.Empty,
                                Name = sm.GetString("name") ?? string.Empty,
                                Version = sm.GetString("version") ?? string.Empty
                            });
                        }
                    }
                }

                if (memObj != null)
                {
                    summary.Memory.ProcessPrivateMb = memObj.GetDouble("process_private_mb");
                    summary.Memory.ProcessWorkingSetMb = memObj.GetDouble("process_working_set_mb");
                    summary.Memory.MonoUsedMb = memObj.GetDouble("mono_used_mb");
                    summary.Memory.CommitChargeMb = memObj.GetDouble("commit_charge_mb");
                    summary.Memory.CommitLimitMb = memObj.GetDouble("commit_limit_mb");
                    summary.Memory.DxgiLocalMb = memObj.GetDouble("dxgi_vram_usage_mb");
                    summary.Memory.DxgiBudgetMb = memObj.GetDouble("dxgi_vram_budget_mb");
                    summary.Memory.DxgiNonlocalMb = memObj.GetDouble("dxgi_vram_nonlocal_usage_mb");
                    summary.Memory.GcMode = memObj.GetString("gc_mode") ?? string.Empty;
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
                    var bb = TelemetryJson.ParseObject(priorBlackboxJson);
                    summary.System.WineProton = bb.GetString("wine_proton") ?? string.Empty;
                    bbScreen = bb.GetString("screen_type") ?? string.Empty;
                    bbInRaid = bb.GetBool("in_raid") ?? false;
                    bbIsLoading = bb.GetBool("is_loading") ?? false;
                    bbLastFrame = bb.GetLong("last_frame") ?? 0;
                    if (summary.Crash == null)
                        summary.Crash = new CrashRawRecord();
                    summary.Crash.Phase = bb.GetString("phase") ?? string.Empty;
                    summary.Crash.ActivePlugin = bb.GetString("active_plugin") ?? string.Empty;
                    summary.Crash.WineProton = summary.System.WineProton;
                    if (bb.GetArray("breadcrumbs") is JsonArray bc)
                    {
                        foreach (var item in bc)
                            summary.Crash.BlackBoxBreadcrumbs.Add(item.AsString() ?? string.Empty);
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
                    var parsed = JsonSerializer.Deserialize(rawCrashText, TelemetryJsonContext.Default.CrashRawRecord);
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

        bool TryGet(string key, out JsonObject obj)
        {
            obj = null;
            if (!serializedByKey.TryGetValue(key, out string raw) || string.IsNullOrEmpty(raw)) return false;
            return TelemetryJson.TryParseObject(raw, out obj);
        }

        // mods.json
        if (TryGet("mods", out var modsObj))
        {
            try
            {
                if (modsObj.GetArray("mods") is JsonArray arr)
                {
                    summary.System.ClientModsCount = arr.Count;
                    foreach (var m in arr.OfType<JsonObject>())
                    {
                        summary.Mods.Add(new ModEntryDto
                        {
                            Guid = m.GetString("guid") ?? string.Empty,
                            Name = m.GetString("name") ?? string.Empty,
                            Version = m.GetString("version") ?? string.Empty,
                            ProductVersion = m.GetString("product_version") ?? string.Empty,
                            AssemblyName = m.GetString("assembly_name") ?? string.Empty,
                            Enabled = m.GetBool("enabled") ?? true
                        });
                    }
                }
                var seenHookNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddHook(string dllName, string ver)
                {
                    if (string.IsNullOrWhiteSpace(dllName) || !seenHookNames.Add(dllName)) return;
                    summary.System.NativeHooks.Add(!string.IsNullOrWhiteSpace(ver) ? $"{dllName} ({ver})" : dllName);
                }
                if (modsObj.GetObject("native_hooks") is JsonObject nh)
                {
                    if (nh.GetArray("root_proxy_dlls") is JsonArray rpd)
                    {
                        foreach (var x in rpd.OfType<JsonObject>())
                            AddHook(x.GetString("name"), x.GetString("product_version") ?? x.GetString("file_version"));
                    }
                    if (nh.GetArray("injected_overlays") is JsonArray ov)
                    {
                        foreach (var x in ov) AddHook(x.AsString(), null);
                    }
                }
                if (modsObj.GetArray("root_graphics_dlls") is JsonArray rgd)
                {
                    foreach (var x in rgd)
                    {
                        if (x is JsonObject xo) AddHook(xo.GetString("name"), xo.GetString("product_version") ?? xo.GetString("file_version"));
                        else AddHook(x.AsString(), null);
                    }
                }
                if (modsObj.GetObject("install_hygiene") is JsonObject hyObj && hyObj.GetArray("warnings") is JsonArray hyw)
                {
                    int warnIdx = 0;
                    foreach (var w in hyw)
                    {
                        string ws = w.AsString();
                        if (string.IsNullOrEmpty(ws)) continue;
                        warnIdx++;
                        bool isInteropShadow = ws.StartsWith("INTEROP_SHADOW_DLL", StringComparison.OrdinalIgnoreCase);
                        string kind = ws.Split(':')[0];
                        string detailToken = ws.Length > kind.Length + 1 ? ws.Substring(kind.Length + 1) : string.Empty;
                        string suffix = new string(detailToken.Where(c => char.IsLetterOrDigit(c) || c == '_').Take(48).ToArray()).ToUpperInvariant();
                        string id = string.IsNullOrEmpty(suffix)
                            ? $"INSTALL_HYGIENE_{kind}_{warnIdx}"
                            : $"INSTALL_HYGIENE_{kind}_{suffix}";
                        summary.Findings.Add(new Finding
                        {
                            Id = id,
                            Severity = isInteropShadow ? FindingSeverity.Critical : FindingSeverity.Medium,
                            Category = isInteropShadow ? "conflict" : "hygiene",
                            Domain = "mods",
                            Title = isInteropShadow
                                ? $"Critical interop shadow DLL detected: {ws}"
                                : $"Install hygiene warning: {ws}",
                            Detail = isInteropShadow
                                ? "A managed DLL inside BepInEx/plugins has the same assembly name as an IL2CPP interop assembly in BepInEx/interop. On BepInXDX <= be.102 it shadows the interop DLL and breaks Fika.Core / other mods (Il2CppReferenceArray or InterfaceMarshaler COMException); on BepInXDX >= be.103 BepInXDX ignores the plugin copy and mods expecting managed APIs fail with MissingMethodException."
                                : ws,
                            Recommendation = isInteropShadow
                                ? "Delete the shadowed managed DLL (e.g. stale Newtonsoft.Json.dll) from BepInEx/plugins or update the mod to a System.Text.Json build."
                                : "Resolve duplicate DLLs or non-standard install path before troubleshooting mod conflicts."
                        });
                    }
                }
            }
            catch { }
        }

        // configs.json (or configs_changed.json)
        if (TryGet("configs", out var cfgObj) || TryGet("configs_changed", out cfgObj))
        {
            try
            {
                if (cfgObj.GetArray("entries") is JsonArray arr)
                {
                    foreach (var c in arr.OfType<JsonObject>())
                    {
                        string sec = c.GetString("section") ?? string.Empty;
                        string key = c.GetString("key") ?? string.Empty;
                        string rawVal = c.GetString("value") ?? string.Empty;
                        string rawDef = c.GetString("default_value") ?? string.Empty;
                        if (PrivacyScrubber.IsSensitiveConfigKey(sec, key))
                        {
                            rawVal = PrivacyScrubber.ScrubConfigValue(sec, key, rawVal);
                            rawDef = PrivacyScrubber.ScrubConfigValue(sec, key, rawDef);
                        }
                        summary.Configs.Add(new ConfigEntryDto
                        {
                            Guid = c.GetString("guid") ?? string.Empty,
                            PluginName = c.GetString("plugin_name") ?? string.Empty,
                            Section = sec,
                            Key = key,
                            Value = rawVal,
                            DefaultValue = rawDef,
                            IsDefault = c.GetBool("is_default") ?? !(c.GetBool("changed") ?? false)
                        });
                    }
                }
            }
            catch { }
        }

        // errors.json
        if (TryGet("errors", out var errObj))
        {
            try
            {
                summary.TotalErrors = errObj.GetLong("total_errors") ?? 0;
                long realCnt = 0, noiseCnt = 0;
                if (errObj.GetArray("errors") is JsonArray arr)
                {
                    foreach (var e in arr.OfType<JsonObject>())
                    {
                        long c = e.GetLong("count") ?? 1;
                        bool isNoise = e.GetBool("is_noise") ?? false;
                        if (isNoise) noiseCnt += c; else realCnt += c;
                        if (summary.TopErrors.Count < 200)
                        {
                            var dto = new ErrorSummaryItemDto
                            {
                                Count = c,
                                Source = e.GetString("source") ?? string.Empty,
                                AttributedAssembly = e.GetString("attributed_assembly") ?? string.Empty,
                                TopFrame = e.GetString("top_mod_frame") ?? string.Empty,
                                KillsCoroutine = e.GetBool("kills_coroutine") ?? false,
                                CoroutineMethod = e.GetString("coroutine_method") ?? string.Empty,
                                IsNoise = isNoise,
                                FirstFrame = e.GetInt("first_frame") ?? 0,
                                LastFrame = e.GetInt("last_frame") ?? 0,
                                Message = e.GetString("sample_message") ?? e.GetString("type_or_prefix") ?? string.Empty,
                                SampleStack = e.GetString("sample_stack") ?? string.Empty
                            };
                            if (e.GetArray("throwing_frame_patchers") is JsonArray tp)
                                foreach (var tpItem in tp) if (tpItem != null) dto.ThrowingPatchers.Add(tpItem.AsString());
                            else if (e.GetArray("harmony_patchers") is JsonArray hp)
                                foreach (var hpItem in hp) if (hpItem != null) dto.ThrowingPatchers.Add(hpItem.AsString());
                            if (e.GetArray("ancestor_dmd_patchers") is JsonArray ap)
                            {
                                foreach (var a in ap.OfType<JsonObject>())
                                {
                                    var ad = new AncestorDmdDto
                                    {
                                        Method = a.GetString("method") ?? string.Empty,
                                        Depth = a.GetInt("depth") ?? 0
                                    };
                                    if (a.GetArray("owners") is JsonArray ao)
                                        foreach (var o in ao) if (o != null) ad.Owners.Add(o.AsString());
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
                if (memSnap.GetObject("asset_bundles") is JsonObject ab)
                    summary.Memory.AssetBundlesLoaded = ab.GetInt("loaded_count");
                if (memSnap.GetObject("objects_factory") is JsonObject ofObj)
                {
                    summary.Memory.ObjectsFactoryPoolsTotal = ofObj.GetInt("total_pools") ?? ofObj.GetInt("pools_total");
                    summary.Memory.ObjectsFactoryStaleCrossRaid = ofObj.GetInt("stale_cross_raid_total") ?? ofObj.GetInt("stale_cross_raid_count");
                    summary.Memory.ObjectsFactoryZombies = ofObj.GetInt("zombie_total");
                }
                if (memSnap.GetObject("physics_simulation") is JsonObject psObj)
                    summary.Memory.ActiveClothCount = psObj.GetInt("active_cloth_count");
                else if (memSnap.GetObject("physics_and_cloth") is JsonObject pc)
                    summary.Memory.ActiveClothCount = pc.GetInt("active_cloth_count");

                if (memSnap.GetObject("enginefixes_health") is JsonObject ef && ef.GetBool("loaded") == true)
                {
                    string ver = ef.GetString("version") ?? "?";
                    bool disAll = ef.GetBool("disabled_all") ?? (ef.GetBool("master_enabled") == false);
                    int caves = ef.GetInt("active_cave_count") ?? 0;
                    int failed = ef.GetInt("failed_count") ?? ef.GetArray("failed_toggles")?.Count ?? 0;
                    int? natActive = ef.GetInt("native_active");
                    int? natTotal = ef.GetInt("native_total");
                    summary.System.EngineFixesDisabledAll = disAll;
                    summary.System.EngineFixesBanner = disAll
                        ? $"v{ver} (**MASTER DISABLED / DISABLE-ALL**)"
                        : (natActive.HasValue && natTotal.HasValue
                            ? $"v{ver} (native={natActive.Value}/{natTotal.Value}, caves={caves}, failed={failed})"
                            : $"v{ver} (caves={caves}, failed_toggles={failed})");
                }

                AddDomainAnomalies(summary, "memory", memSnap.GetArray("anomalies"));
            }
            catch { }
        }

        // enginefixes.json (SPT 5.0 TelemetryBus contributor snapshot, takes precedence over legacy 4.1 reflection)
        if (TryGet("enginefixes", out var efSnap) || TryGet("ext_enginefixes", out efSnap))
        {
            try
            {
                string ver = efSnap.GetString("version") ?? "?";
                bool disAll = efSnap.GetBool("master_enabled") == false || efSnap.GetBool("disabled_all") == true;
                JsonObject natObj = efSnap.GetObject("native");
                JsonObject natCounts = natObj.GetObject("counts");
                JsonObject sysObj = efSnap.GetObject("systems");
                int? active = natCounts.GetInt("active");
                int? total = natCounts.GetInt("total");
                int caves = natCounts.GetInt("caves") ?? 0;
                int failed = (natCounts.GetInt("failed") ?? 0) + (sysObj.GetInt("faulted") ?? 0);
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
                if (mipObj.GetObject("unity") is JsonObject mu)
                {
                    summary.Memory.MipBudgetMb = mu.GetDouble("budget_mb");
                    summary.Memory.MipUploadRate10s = mu.GetDouble("upload_rate_10s_per_sec")
                        ?? mu.GetDouble("upload_rate_per_sec");
                    summary.Memory.MipUploadsTotal = mu.GetULong("streaming_mipmap_upload_count");
                }
                if (mipObj.GetObject("memory") is JsonObject mm)
                {
                    summary.Memory.MipBudgetMb ??= mm.GetDouble("budget_mb");
                    summary.Memory.MipDesiredMb = mm.GetDouble("desired_texture_mb") ?? mm.GetDouble("desired_mb");
                    summary.Memory.MipCurrentMb = mm.GetDouble("current_texture_mb") ?? mm.GetDouble("current_mb");
                    summary.Memory.MipDormantNonstreamMb = mm.GetDouble("dormant_nonstream_mb");
                    summary.Memory.MipUploadRate10s ??= mm.GetDouble("upload_rate_10s_per_sec") ?? mm.GetDouble("upload_rate_per_sec");
                    summary.Memory.MipUploadsTotal ??= mm.GetULong("upload_count");
                }
                AddDomainAnomalies(summary, "mipstreaming", mipObj.GetArray("anomalies"));
            }
            catch { }
        }

        // scene.json, culling.json, bots.json, leaks.json
        if (TryGet("scene", out var sceneObj))
        {
            try
            {
                if (sceneObj.GetObject("render_textures") is JsonObject rtObj)
                {
                    var dg = rtObj.GetArray("duplicate_groups") ?? rtObj.GetArray("duplicate_render_textures");
                    if (dg != null) summary.Memory.DuplicateRtGroups = dg.Count;
                }
                AddDomainAnomalies(summary, "scene", sceneObj.GetArray("anomalies"));
            }
            catch { }
        }
        if (TryGet("culling", out var cullObj))
            try { AddDomainAnomalies(summary, "culling", cullObj.GetArray("anomalies")); } catch { }
        if (TryGet("bots", out var botsObj))
            try { AddDomainAnomalies(summary, "bots", botsObj.GetArray("anomalies")); } catch { }
        if (TryGet("leaks", out var leaksObj))
            try
            {
                if (leaksObj.GetObject("last_scan") is JsonObject lsObj)
                    AddDomainAnomalies(summary, "leaks", lsObj.GetArray("anomalies"));
            }
            catch { }

        // hangs.json
        if (TryGet("hangs", out var hangsObj))
        {
            try
            {
                long freezes = hangsObj.GetLong("total_freezes") ?? 0;
                long loadStalls = 0;
                long gpHitches = 0;
                long loadHitches = 0;
                if (hangsObj.GetArray("events") is JsonArray evArr)
                {
                    long gpFreezes = 0;
                    foreach (var ev in evArr.OfType<JsonObject>())
                    {
                        string kind = ev.GetString("kind") ?? string.Empty;
                        string ctx = ev.GetString("context") ?? string.Empty;
                        string screen = ev.GetString("screen_type") ?? string.Empty;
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
                summary.SampledHitches = hangsObj.GetLong("total_hitches") ?? 0;
                summary.LowFpsBursts = hangsObj.GetLong("total_bursts") ?? 0;
                if (hangsObj.GetObject("mod_cpu_summary") is JsonObject mcsObj && mcsObj.GetArray("by_plugin") is JsonArray byPlug)
                {
                    foreach (var p in byPlug.OfType<JsonObject>().Take(16))
                    {
                        summary.ModCpuSummary.Add(new ModCpuAttributionDto
                        {
                            Guid = p.GetString("guid") ?? string.Empty,
                            Name = p.GetString("name") ?? p.GetString("guid") ?? string.Empty,
                            MainInclusivePct = p.GetDouble("main_inclusive_pct") ?? 0,
                            MainSelfPct = p.GetDouble("main_self_pct") ?? 0,
                            WorkerInclusivePct = p.GetDouble("worker_inclusive_pct") ?? 0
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
                if (harmObj.GetArray("subsystem_suspects") is JsonArray subs)
                {
                    foreach (var s in subs.OfType<JsonObject>())
                    {
                        var dto = new SubsystemSuspectsDto
                        {
                            Subsystem = s.GetString("subsystem") ?? string.Empty,
                            PatchedMethodCount = s.GetInt("patched_method_count") ?? 0,
                            SameMethodCollisions = s.GetInt("same_method_collisions") ?? 0,
                            SameTypeOverlaps = s.GetInt("same_type_overlaps") ?? 0
                        };
                        if (s.GetArray("mods") is JsonArray ma) foreach (var x in ma) if (x != null) dto.Mods.Add(x.AsString());
                        if (s.GetArray("api_touches") is JsonArray aa) foreach (var x in aa) if (x != null) dto.ApiTouches.Add(x.AsString());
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
                if (harmObj.GetArray("collisions") is JsonArray cols)
                {
                    var colList = new List<HarmonyCollisionSummaryDto>();
                    foreach (var c in cols.OfType<JsonObject>())
                    {
                        string tgt = c.GetString("target") ?? string.Empty;
                        string sub = c.GetString("subsystem");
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
                        if (c.GetArray("owners") is JsonArray oa) foreach (var x in oa) if (x != null) dto.Owners.Add(x.AsString());
                        if (c.GetArray("risk_flags") is JsonArray ra) foreach (var x in ra) if (x != null) dto.RiskFlags.Add(x.AsString());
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
                if (harmObj.GetArray("same_type_overlaps") is JsonArray sto)
                {
                    foreach (var c in sto.OfType<JsonObject>().Take(100))
                    {
                        var dto = new HarmonyCollisionSummaryDto
                        {
                            Kind = "same_type",
                            Target = c.GetString("declaring_type") ?? c.GetString("type") ?? string.Empty,
                            Subsystem = c.GetString("subsystem") ?? string.Empty
                        };
                        if (c.GetArray("owners") is JsonArray oa) foreach (var x in oa) if (x != null) dto.Owners.Add(x.AsString());
                        summary.HarmonyCollisions.Add(dto);
                    }
                }

                // SPT 5.0 IL2CPP patch health (ModulePatch.Missing, SharedBodyGuard, [InlinedInto])
                if (harmObj.GetArray("module_patch_missing") is JsonArray mpm)
                {
                    foreach (var x in mpm)
                    {
                        string ms = x.AsString();
                        if (!string.IsNullOrWhiteSpace(ms)) summary.ModulePatchMissing.Add(ms);
                    }
                }
                if (harmObj.GetArray("shared_body_guards") is JsonArray sbg)
                {
                    summary.SharedBodyGuardActiveCount = sbg.Count;
                    int skipped = 0;
                    foreach (var g in sbg.OfType<JsonObject>())
                        skipped += g.GetInt("skipped_foreign_calls") ?? 0;
                    summary.SharedBodyGuardSkippedCalls = skipped;
                }
                summary.InlinedPatchedTargetsCount = harmObj.GetInt("inline_suspects_count") ?? 0;
            }
            catch { }
        }

        // il2cpp.json (SPT 5.0 CoreCLR heap, Il2CppObjectPool, ClassInjector)
        if (TryGet("il2cpp", out var ilObj))
        {
            try
            {
                if (ilObj.GetObject("coreclr_gc") is JsonObject clr)
                    summary.Memory.CoreClrHeapMb = clr.GetDouble("total_memory_mb") ?? summary.Memory.CoreClrHeapMb;
                if (ilObj.GetObject("object_pool") is JsonObject pool)
                {
                    int? liveCached = pool.GetInt("live_cached_entries");
                    int? liveDisplaced = pool.GetInt("live_displaced_entries");
                    if (liveCached.HasValue || liveDisplaced.HasValue)
                        summary.Memory.Il2CppPoolLive = (liveCached ?? 0) + (liveDisplaced ?? 0);
                    if (liveDisplaced.HasValue)
                        summary.Memory.Il2CppPoolDisplaced = liveDisplaced.Value;
                }
                if (ilObj.GetObject("class_injector") is JsonObject ci)
                {
                    int? inj = ci.GetInt("injected_types_count");
                    if (inj.HasValue && inj.Value >= 0) summary.Memory.ClassInjectorCount = inj.Value;
                }
            }
            catch { }
        }

        // session_raids.json
        if (TryGet("session_raids", out var srObj) && srObj.GetArray("raids") is JsonArray raidsArr)
        {
            try
            {
                foreach (var r in raidsArr.OfType<JsonObject>())
                {
                    var endObj = r.GetObject("end");
                    summary.SessionRaids.Add(new RaidLedgerRowDto
                    {
                        RaidIndex = r.GetInt("raid_index") ?? 0,
                        Map = r.GetString("map") ?? string.Empty,
                        DurationSec = r.GetDouble("duration_sec"),
                        LoadSec = r.GetDouble("load_sec"),
                        UnloadSec = r.GetDouble("exfil_unload_sec") ?? r.GetDouble("unload_sec"),
                        EndPrivateMb = r.GetDouble("end_private_mb") ?? endObj.GetDouble("process_private_mb"),
                        EndMonoMb = r.GetDouble("end_mono_heap_mb") ?? endObj.GetDouble("mono_used_mb"),
                        EndNonstreamTexMb = r.GetDouble("end_non_streaming_mb") ?? endObj.GetDouble("non_streaming_tex_mb"),
                        EndBundles = r.GetInt("end_bundle_count") ?? endObj.GetInt("bundle_count"),
                        EndPools = r.GetInt("end_pools_count") ?? endObj.GetInt("pools_count"),
                        EndDontDestroyPools = r.GetInt("end_dont_destroy_pools_count") ?? endObj.GetInt("dont_destroy_pools_count"),
                        EndDxgiLocalMb = r.GetDouble("end_dxgi_local_mb") ?? endObj.GetDouble("dxgi_local_mb"),
                        EndDxgiNonlocalMb = r.GetDouble("end_dxgi_nonlocal_mb") ?? endObj.GetDouble("dxgi_nonlocal_mb"),
                        MipUploadsDelta = r.GetULong("mip_uploads_delta")
                    });
                }
            }
            catch { }
        }
    }

    private static void AddDomainAnomalies(BundleSummary summary, string domain, JsonArray arr)
    {
        if (arr == null) return;
        foreach (var item in arr)
        {
            string raw = item.AsString();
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
