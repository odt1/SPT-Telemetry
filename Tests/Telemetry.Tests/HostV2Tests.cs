using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Host.Forensics;
using OdtTelemetry.Host.Orchestration;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;

namespace OdtTelemetry.Tests;

internal static class HostV2Tests
{
    public static void RunAll(string modRoot, Action<string, Action> run, Action<bool, string> assert)
    {
        run("Host v2: ReportHtmlRenderer HTML5 script-escape and KnownIssuesEngine key/version/F10 guards", () => TestHtmlEscapeAndKnownIssues(assert));
        run("Host v2: CrashSymbolizer Iced x64 disassembly, R14/module-path sanitization, and null-safe Markdown", () => TestCrashSymbolizer(assert));
        run("Host v2: LiveOrchestrator watch CSRF, Host, Content-Type, and body-size hardening", () => TestWatchCsrfValidation(assert));
        run("Host v2: CaptureHandle parity, path-traversal guard, temp cleanup, DiffEngine, TriageEngine, and LogAndTimelineQuery", () => TestCaptureDiffTriageAndQueries(assert));
        run("Host v2: WaitsAndExplainEngine CSV quoting and Butterfly schema parsing", () => TestWaitsAndButterfly(assert));
        run("Host v2: CliHelp covers every command, all 17 domains, all 27 actions, mutators, and env", () => TestCliHelpCoverage(assert));
        run("Host v2: Core-review regression invariants across Client, Native, Preloader, and Packaging", () => TestCoreReviewInvariants(modRoot, assert));
        run("Host v2: v2.0.1 live-capture regressions (WPR profile, gpuprobe 160/idempotency/callers, CaptureStore Private MB/status, ledger, leaks)", () => TestLiveCaptureRegressions(modRoot, assert));
        run("Host v2: v2.0.2 waits ReadyThread/wakers, PresentMon SUMMARY/diff/sql, ETW butterfly+JIT, app_version, watchdog fast-path, explain fallback", () => TestV202ForensicsAndClientFixes(modRoot, assert));
        run("Host v3 (SPT 5.0): Offline GameAssembly.dll IL2CPP crash symbolizer & SPT 5.0 Client/Preloader invariants", () => TestSpt5Il2CppPortInvariants(modRoot, assert));
        run("Host v3 (SPT 5.0 Phase 2): UnityExplorerXDX triple-gate, TelemetryBus, IL2CPP probe/gpuprobe guards, and CLI eval/ue help", () => TestSpt5Phase2Platform(modRoot, assert));
        run("Host v3 (SPT 5.0 Phase 3): RenderStack, RaidControl/MenuAutomation, MipStreaming, Culling+HiZ, Bots, Error/Leak/UI domains", () => TestSpt5Phase3Domains(modRoot, assert));
        run("Host v3.0.0-alpha.1 pre-release regressions: Unity 6 SetPass/diff, BepInXDX logs, EF5 banner, CLI flags, native/client guards", () => TestV300Alpha1PreReleaseRegressions(modRoot, assert));
    }

    private static void TestHtmlEscapeAndKnownIssues(Action<bool, string> assert)
    {
        string rawJson = "{\"msg\":\"</script><!-- <script>alert(1)</script> & \u2028\u2029\"}";
        string html = ReportHtmlRenderer.RenderFromJson(rawJson);
        string marker = "<script id=\"telem-data\" type=\"application/json\">";
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        assert(start > 0, "Missing telem-data script tag in REPORT.html");
        start += marker.Length;
        int end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        assert(end > start, "Unterminated telem-data script tag");
        string payload = html.Substring(start, end - start);
        assert(!payload.Contains("</script>", StringComparison.OrdinalIgnoreCase), "Raw </script> leaked into HTML script payload");
        assert(!payload.Contains("<!--", StringComparison.Ordinal), "Raw <!-- leaked into HTML script payload");
        assert(!payload.Contains("<", StringComparison.Ordinal) && !payload.Contains(">", StringComparison.Ordinal), "Unescaped < or > in HTML script payload");
        assert(!payload.Contains("&", StringComparison.Ordinal), "Unescaped & in HTML script payload");
        assert(!payload.Contains('\u2028') && !payload.Contains('\u2029'), "Unescaped JS line separator in HTML script payload");

        var catalog = KnownIssuesEngine.LoadEmbeddedCatalog();

        // Telemetry on F10 + RealSoundSimulation on F10 -> fires CONFLICT_F10_REALSOUNDSIMULATION
        var sF10 = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Name = "ODT-Telemetry", Version = "v2.0.0" },
                new() { Guid = "com.rss.realsound", Name = "RealSoundSimulation", Version = "v1.2" }
            },
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Section = "Hotkeys", Key = "Save Replay Hotkey", Value = "F10", DefaultValue = "F10", IsDefault = true },
                new() { Guid = "com.rss.realsound", Section = "Audio", Key = "Reload Config Hotkey", Value = "F10", DefaultValue = "F10", IsDefault = true }
            }
        };
        KnownIssuesEngine.EvaluateInto(sF10, catalog);
        assert(sF10.Findings.Any(f => f.Id == "CONFLICT_F10_REALSOUNDSIMULATION"), "Expected CONFLICT_F10_REALSOUNDSIMULATION when both use F10");

        // Telemetry rebound to F9 -> must NOT trigger F10 collision
        var sF9 = new BundleSummary
        {
            Mods = sF10.Mods,
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Section = "Hotkeys", Key = "Save Replay Hotkey", Value = "F9", DefaultValue = "F10", IsDefault = false },
                new() { Guid = "com.rss.realsound", Section = "Audio", Key = "Reload Config Hotkey", Value = "F10", DefaultValue = "F10", IsDefault = true }
            }
        };
        KnownIssuesEngine.EvaluateInto(sF9, catalog);
        assert(!sF9.Findings.Any(f => f.Id == "CONFLICT_F10_REALSOUNDSIMULATION"), "Must not trigger F10 conflict when Telemetry is rebound to F9");

        // KeyContains must only match Key, NOT Section (test with Brighter Interiors rule)
        var sSectionOnly = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Name = "EngineFixes", Version = "0.30.0" },
                new() { Guid = "com.test.bi", Name = "Brighter Interiors", Version = "1.0.0" }
            },
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Section = "Remove redundant per-frame memory allocations", Key = "Unrelated", Value = "False", DefaultValue = "True", IsDefault = false },
                new() { Guid = "com.odt.enginefixes", Section = "Memory", Key = "Remove redundant per-frame memory allocations", Value = "False", DefaultValue = "True", IsDefault = false }
            }
        };
        KnownIssuesEngine.EvaluateInto(sSectionOnly, catalog);
        assert(!sSectionOnly.Findings.Any(f => f.Id == "CONFLICT_BRIGHTER_INTERIORS_FRAME_ALLOCS"), "Disabled per-frame memory allocations key should suppress Brighter Interiors conflict");

        // Version normalization with leading 'v' and 2-part vs 3-part versions
        assert(KnownIssuesEngine.VersionInRange("v1.2", "1.2.0", "1.2.0"), "v1.2 should normalize equal to 1.2.0");
        assert(!KnownIssuesEngine.VersionInRange("v1.1", "1.2.0", null), "v1.1 should be below 1.2.0");
    }

    private static void TestCrashSymbolizer(Action<bool, string> assert)
    {
        // x86-64: 48 89 E5 = mov rbp,rsp; 48 8B 00 = mov rax,[rax]; C3 = ret
        string asm = CrashSymbolizer.DisassembleAroundRip("4889E5488B00C3", 0x0000000140001003UL, 3);
        assert(asm.Contains("=> 0x0000000140001003", StringComparison.Ordinal), $"Expected RIP marker in disassembly, got:\n{asm}");
        assert(asm.Contains("mov", StringComparison.OrdinalIgnoreCase) && asm.Contains("ret", StringComparison.OrdinalIgnoreCase), $"Expected mov + ret in disassembly, got:\n{asm}");

        assert(CrashSymbolizer.IsValidHex64("0x1a2b3c4d"), "Valid hex64 rejected");
        assert(CrashSymbolizer.IsValidHex64("DEADBEEF00112233"), "Valid 16-digit hex64 rejected");
        assert(!CrashSymbolizer.IsValidHex64("0x1234 & calc.exe"), "Shell metachar in r14Hex not rejected");
        assert(!CrashSymbolizer.IsValidHex64("--flag"), "Flag injection in r14Hex not rejected");
        assert(!CrashSymbolizer.IsValidHex64("0x12345678901234567"), "Oversized hex64 not rejected");

        assert(CrashSymbolizer.IsSafeModuleFileName("UnityPlayer.dll"), "Safe module name rejected");
        assert(!CrashSymbolizer.IsSafeModuleFileName(@"..\..\Windows\System32\ntdll.dll"), "Parent traversal in module name not rejected");
        assert(!CrashSymbolizer.IsSafeModuleFileName(@"\\evil\share\foo.dll"), "UNC path in module name not rejected");
        assert(!CrashSymbolizer.IsSafeModuleFileName(@"C:\Windows\System32\kernel32.dll"), "Rooted path in module name not rejected");
        assert(!CrashSymbolizer.IsSafeModuleFileName("sub/foo.dll"), "Slash in module name not rejected");

        string mdNull = CrashSymbolizer.RenderMarkdown(null);
        assert(mdNull.Contains("No crash record", StringComparison.OrdinalIgnoreCase), "Null CrashRawRecord should render safe placeholder");

        string mdEmptyLists = CrashSymbolizer.RenderMarkdown(new CrashRawRecord
        {
            ExceptionCodeHex = "0xC0000005",
            ExceptionName = "ACCESS_VIOLATION",
            Registers = null,
            Stack = null,
            Modules = null,
            BlackBoxBreadcrumbs = null,
            TdrEvents = null
        });
        assert(mdEmptyLists.Contains("0xC0000005", StringComparison.Ordinal), "Null-collection CrashRawRecord should render cleanly");
    }

    private static void TestWatchCsrfValidation(Action<bool, string> assert)
    {
        var ok = LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "application/json", 20);
        assert(ok.StatusCode == 200, $"Valid local POST /trigger should pass, got {ok.StatusCode}: {ok.Error}");

        var okEmpty = LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "localhost:7778", null, null, "none", null, 0);
        assert(okEmpty.StatusCode == 200, $"Valid empty POST /trigger with Sec-Fetch-Site=none should pass, got {okEmpty.StatusCode}");

        assert(LiveOrchestrator.ValidateWatchRequest(false, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "application/json", 10).StatusCode == 403, "Non-loopback must return 403");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "GET", "/trigger", "127.0.0.1:7778", null, null, null, null, 0).StatusCode == 405, "GET must return 405");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/other", "127.0.0.1:7778", null, null, null, "application/json", 10).StatusCode == 404, "Wrong path must return 404");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "evil.example:7778", null, null, null, "application/json", 10).StatusCode == 403, "Non-loopback Host must return 403");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", "http://evil.com", null, null, "application/json", 10).StatusCode == 403, "Origin header must return 403");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, "http://evil.com/x", null, "application/json", 10).StatusCode == 403, "Referer header must return 403");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, "cross-site", "application/json", 10).StatusCode == 403, "Cross-site Sec-Fetch-Site must return 403");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "application/json", 20000).StatusCode == 413, ">16 KB body must return 413");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "text/plain", 10).StatusCode == 415, "Non-JSON Content-Type must return 415");
    }

    private static void TestCaptureDiffTriageAndQueries(Action<bool, string> assert)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_hostv2_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // Build capture A (v1 changed-only configs + rich snapshots) and zip it
            string dirA = Path.Combine(tmp, "capA");
            Directory.CreateDirectory(Path.Combine(dirA, "snapshots"));
            Directory.CreateDirectory(Path.Combine(dirA, "logs"));

            File.WriteAllText(Path.Combine(dirA, "status.json"), """
            {
              "captured_at_utc": "2026-12-13T00:00:02Z",
              "status": { "map": "Factory", "in_raid": true, "version": "2.0.0" },
              "system": {
                "display": { "width": 2560, "height": 1440 },
                "eft_graphics": { "game_fps_limit": 120, "disable_game_fps_limit": true },
                "eft_game": { "set_affinity_to_logical_cores": true },
                "memory": { "gc_mode": "Enabled" }
              }
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "frames.csv"),
                "qpc_ticks,frame,time_s,dt_ms\n1000,100,0.0,10.0\n2000,101,1.0,10.0\n3000,102,2.0,10.0\n",
                Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "memory.json"), """
            {
              "enginefixes_health": { "loaded": false, "version": "0.30.0" },
              "anomalies": [ "HIGH_POOLS:999" ]
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "leaks.json"), """
            {
              "last_scan": { "anomalies": [ "UNION_CRASH_HAZARD_SERVER_AIRDROP:1" ] }
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "culling.json"), """
            {
              "anomalies": [ "DISABLER_LOCK_MISMATCH:2" ]
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "gpuprobe.json"), """
            {
              "last_result": {
                "duration_sec": 3.0,
                "frames_sampled": 120,
                "total_gpu_p50_ms": 6.5,
                "passes": [ { "name": "BeforeImageEffects/XeGTAO", "gpu_p50_ms": 1.2 } ]
              }
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "session_raids.json"), """
            {
              "raids": [
                { "raid_index": 1, "map": "Factory", "exfil_unload_sec": 4.2, "end_mono_heap_mb": 1450.0 }
              ]
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "shadows.json"), """
            {
              "sun": { "shadows": "Soft" },
              "shadow_caster_census": {
                "skipped_in_fast_replay": false,
                "total_active": 420,
                "by_distance": { "0-50m": 120, "50-150m": 300 }
              }
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "configs_changed.json"), """
            {
              "entries": [
                { "guid": "com.test.mod", "section": "Gen|eral", "key": "Rate", "value": "5", "default_value": "1", "is_default": false },
                { "guid": "com.test.mod", "section": "Gen|eral", "key": "Rate", "value": "5", "default_value": "1", "is_default": false }
              ]
            }
            """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(dirA, "snapshots", "errors.json"), """
            {
              "errors": [
                { "count": 2, "source": "Unity", "attributed_assembly": "ModA", "message": "NullReferenceException: boom", "kills_coroutine": false, "sample_stack": "line1\nline2\nline3\nline4\nline5" },
                { "count": 3, "source": "Unity", "attributed_assembly": "ModA", "message": "NullReferenceException: boom", "kills_coroutine": true, "coroutine_method": "ModA.VisionLoop.MoveNext", "sample_stack": "short" }
              ]
            }
            """, Encoding.UTF8);

            // Midnight wrap test log line: 23:59:59 local time when capDt.ToLocalTime() is anchored near 00:00:02
            DateTime utcAnchor = new DateTime(2026, 12, 13, 0, 0, 2, DateTimeKind.Utc);
            DateTime localAnchor = utcAnchor.ToLocalTime();
            TimeSpan wrapBefore = (localAnchor.AddSeconds(-3.0)).TimeOfDay;
            string wrapLine = $"[{wrapBefore:hh\\:mm\\:ss}.100] WRAP_MARKER_HIT\n";
            File.WriteAllText(Path.Combine(dirA, "logs", "LogOutput.log"), wrapLine, Encoding.UTF8);

            string zipA = Path.Combine(tmp, "capA.zip");
            ZipFile.CreateFromDirectory(dirA, zipA);

            // Verify CaptureHandle on zip: parity, path-traversal guard, temp cleanup
            string matPath;
            using (var capA = CaptureHandle.Open(zipA))
            {
                assert(!capA.FileExists("../outside.txt"), "Path traversal must be rejected in FileExists");
                assert(capA.ReadText("..\\outside.txt") == null, "Path traversal must be rejected in ReadText");
                assert(capA.MaterializeFileToDisk("../outside.txt") == null, "Path traversal must be rejected in MaterializeFileToDisk");

                matPath = capA.MaterializeFileToDisk("frames.csv");
                assert(!string.IsNullOrEmpty(matPath) && File.Exists(matPath), "MaterializeFileToDisk should extract valid zip entry");

                var sum = capA.BuildSummary();
                assert(sum.System.DisplayResolution == "2560x1440", $"Expected display resolution fallback, got '{sum.System.DisplayResolution}'");
                assert(sum.System.FpsLimit == null, "disable_game_fps_limit=true must suppress FpsLimit");
                assert(sum.System.OnlyPhysicalCoresSetting == true, "Expected set_affinity_to_logical_cores fallback");
                assert(sum.Memory.GcMode == "Enabled", $"Expected system.memory.gc_mode fallback, got '{sum.Memory.GcMode}'");
                assert(string.IsNullOrEmpty(sum.System.EngineFixesBanner), "EngineFixes loaded=false must not set banner");
                assert(sum.Findings.Any(f => f.Id == "HIGH_POOLS"), "Anomaly Id should strip :payload suffix");
                assert(sum.Findings.Any(f => f.Id == "UNION_CRASH_HAZARD_SERVER_AIRDROP"), "leaks.last_scan.anomalies must be ingested");
                assert(sum.Findings.Any(f => f.Id == "DISABLER_LOCK_MISMATCH"), "culling.anomalies must be ingested");
                assert(sum.GpuProbe != null && sum.GpuProbe.FramesSampled == 120 && sum.GpuProbe.Passes.Count == 1, "gpuprobe.json last_result must be ingested");
                assert(sum.SessionRaids.Count == 1 && sum.SessionRaids[0].UnloadSec == 4.2 && sum.SessionRaids[0].EndMonoMb == 1450.0, "session_raids exfil_unload_sec & end_mono_heap_mb parity failed");

                string dedupErr = LogAndTimelineQuery.QueryErrors(capA, null, excludeNoise: false, dedupe: true, sinceFrame: null);
                assert(dedupErr.Contains("COROUTINE_KILLED:ModA.VisionLoop.MoveNext", StringComparison.Ordinal), $"--dedupe lost CoroutineMethod:\n{dedupErr}");

                string shadowMd = LogAndTimelineQuery.SummarizeOfflineDomains(capA, new[] { "shadows", "memory" });
                assert(shadowMd.Contains("0-50m=120", StringComparison.Ordinal), $"Expected by_distance buckets in shadows summary:\n{shadowMd}");
                assert(shadowMd.Contains("Private=-", StringComparison.Ordinal), $"Null double? should render '-' not blank MB:\n{shadowMd}");

                string logHit = LogAndTimelineQuery.QueryLogs(capA, "logoutput", "WRAP_MARKER_HIT", aroundFrame: 100, aroundTimeS: null, windowSec: 5.0, limit: 20);
                assert(logHit.Contains("WRAP_MARKER_HIT", StringComparison.Ordinal), $"Expected around-frame log hit:\n{logHit}");
            }
            assert(!File.Exists(matPath), "CaptureHandle.Dispose must delete materialized temp directory");

            // Build capture B (v2 full configs with extra default key + changed value containing pipe)
            string dirB = Path.Combine(tmp, "capB");
            Directory.CreateDirectory(Path.Combine(dirB, "snapshots"));
            File.WriteAllText(Path.Combine(dirB, "status.json"), "{\"status\":{\"map\":\"Factory\"}}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirB, "frames.csv"), "qpc_ticks,frame,time_s,dt_ms\n1000,1,0.0,12.0\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirB, "snapshots", "configs.json"), """
            {
              "entries": [
                { "guid": "com.test.mod", "section": "Gen|eral", "key": "Rate", "value": "5", "default_value": "1", "is_default": false },
                { "guid": "com.test.mod", "section": "DefaultSec", "key": "Untouched", "value": "True", "default_value": "True", "is_default": true }
              ]
            }
            """, Encoding.UTF8);

            using (var capA = CaptureHandle.Open(zipA))
            using (var capB = CaptureHandle.Open(dirB))
            {
                string diffMd = DiffEngine.RenderMarkdownDiff(capA, capB, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "configs" });
                assert(diffMd.Contains("Configs are identical", StringComparison.Ordinal), $"v1 changed-only vs v2 full default should not produce false diffs:\n{diffMd}");
            }

            // Corrupt zip + valid zip in TriageEngine must survive without throwing
            string corruptZip = Path.Combine(tmp, "broken.zip");
            File.WriteAllText(corruptZip, "NOT A VALID ZIP", Encoding.UTF8);
            var (triageMd, triageSum) = TriageEngine.RunTriage(new[] { corruptZip, zipA, dirB });
            assert(triageMd.Contains("2 replay(s)", StringComparison.Ordinal), $"Triage should skip corrupt zip and summarize 2 valid targets:\n{triageMd}");
            assert(triageSum != null, "Triage returned null summary");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestWaitsAndButterfly(Action<bool, string> assert)
    {
        var cols = WaitsAndExplainEngine.SplitCsvLine("12345,Main,MonoJIT,\"System.Collections.Generic.Dictionary<string, int>.TryGetValue\",1");
        assert(cols.Count == 5, $"Expected 5 CSV fields, got {cols.Count}");
        assert(cols[3] == "System.Collections.Generic.Dictionary<string, int>.TryGetValue", $"Quoted comma corrupted: '{cols[3]}'");

        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_bf_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            File.WriteAllText(Path.Combine(tmp, "status.json"), "{\"status\":{\"map\":\"Labs\"}}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tmp, "etw_butterfly.json"), """
            {
              "top_inclusive": [
                {
                  "name": "UnityPlayer.dll!RenderLoop",
                  "excl_hits": 42,
                  "uni_hits": 100,
                  "multi_hits": 25,
                  "callers": [ { "name": "PlayerLoop", "hits": 90 } ],
                  "callees": [ { "name": "DrawMesh", "hits": 55 } ]
                }
              ]
            }
            """, Encoding.UTF8);

            using var cap = CaptureHandle.Open(tmp);
            string md = WaitsAndExplainEngine.QueryButterfly(cap, symbolRegex: null, moduleFilter: "UnityPlayer", callers: true, callees: true);
            assert(md.Contains("UnityPlayer.dll!RenderLoop", StringComparison.Ordinal), $"Butterfly missed function name:\n{md}");
            assert(md.Contains("samples=125", StringComparison.Ordinal), $"Butterfly missed uni_hits+multi_hits=125:\n{md}");
            assert(md.Contains("PlayerLoop (90)", StringComparison.Ordinal), $"Butterfly missed object callers:\n{md}");
            assert(md.Contains("DrawMesh (55)", StringComparison.Ordinal), $"Butterfly missed object callees:\n{md}");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestCliHelpCoverage(Action<bool, string> assert)
    {
        string overview = CliHelp.GetOverviewText();
        assert(!string.IsNullOrWhiteSpace(overview) && !overview.Contains('\u2014') && !overview.Contains('\u2013'),
            "CliHelp overview must be non-empty and free of em/en dashes");

        string[] cmds =
        {
            "doctor", "list", "report", "triage", "diff", "compare", "explain", "spikes",
            "waits", "butterfly", "logs", "timeline", "errors", "harmony", "configs", "snap",
            "sql", "crash", "rva", "status", "caps", "action", "inspect", "type", "eval", "ue",
            "flush", "probe", "nprobe", "gpuprobe", "alloc", "bench", "capture", "smoke", "watch", "harvest"
        };
        foreach (string c in cmds)
        {
            string h = CliHelp.GetHelpText(c);
            assert(!string.IsNullOrWhiteSpace(h) && h.Contains("USAGE", StringComparison.Ordinal),
                $"Missing or malformed CLI help text for command '{c}'");
            assert(!h.Contains('\u2014') && !h.Contains('\u2013'), $"CLI help for '{c}' contains em/en dash");
            assert(!h.Contains("com.odt.enginefixes", StringComparison.OrdinalIgnoreCase) && !h.Contains("Hollywood", StringComparison.OrdinalIgnoreCase),
                $"CLI help for '{c}' should use generic mod names instead of concrete third-party mod names");
        }

        string domHelp = CliHelp.GetHelpText("domains");
        string[] all17Domains =
        {
            "mods", "configs", "player_state", "shadows", "scene", "mipstreaming", "culling",
            "memory", "bots", "harmony", "leaks", "errors", "hangs", "session_raids", "ui",
            "il2cpp", "ue"
        };
        foreach (string d in all17Domains)
            assert(domHelp.Contains(d, StringComparison.Ordinal), $"CliHelp 'domains' missing domain '{d}'");

        string actHelp = CliHelp.GetHelpText("actions");
        string[] all27Actions =
        {
            "core/set_config", "core/mutator", "core/inspect", "core/screenshot", "core/modprofiler",
            "weather/set", "weather/lock", "raid/pose", "raid/freeze_cam", "raid/ads",
            "menu/state", "menu/select_character", "menu/start_raid", "menu/leave_raid",
            "bots/pause_ai", "bots/clear", "bots/spawn",
            "watchdogs/clear_errors", "debug/hang", "debug/burst",
            "il2cpp/resolve_rva", "il2cpp/dump_type", "il2cpp/list_types",
            "ue/eval", "ue/inspect", "ue/hooks", "ue/ui"
        };
        foreach (string a in all27Actions)
            assert(actHelp.Contains(a, StringComparison.Ordinal), $"CliHelp 'actions' missing action '{a}'");

        string typeHelp = CliHelp.GetHelpText("type");
        foreach (string tok in new[] { "--assemblies", "--search", "--list", "--assembly", "--namespace", "--limit" })
            assert(typeHelp.Contains(tok, StringComparison.Ordinal), $"CliHelp 'type' missing '{tok}'");

        string mutHelp = CliHelp.GetHelpText("mutators");
        foreach (string tok in new[] { "bepinex:", "unity:QualitySettings.", "eft:SunLight.", "eft:DistantShadow.enabled", "eft:Weather.", "eft:Bots.PauseAI", "camera_pan", "capture_screenshots" })
            assert(mutHelp.Contains(tok, StringComparison.Ordinal), $"CliHelp 'mutators' missing '{tok}'");

        string envHelp = CliHelp.GetHelpText("env");
        assert(envHelp.Contains("TELEM_SYMBOLS_PATH", StringComparison.Ordinal) && envHelp.Contains("Enable Remote Control", StringComparison.Ordinal),
            "CliHelp 'env' missing key env/default documentation");
    }

    private static void TestCoreReviewInvariants(string modRoot, Action<bool, string> assert)
    {
        // Duplicate Client/Core/DiagHeuristics.cs must stay deleted
        assert(!File.Exists(Path.Combine(modRoot, "Client", "Core", "DiagHeuristics.cs")),
            "Duplicate Client/Core/DiagHeuristics.cs must not exist (single source of truth is Shared/Analysis/DiagHeuristics.cs)");

        // Native crash handler must never re-introduce VEH or VCH
        string crashC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_crash.c"), Encoding.UTF8);
        assert(!crashC.Contains("AddVectoredContinueHandler", StringComparison.Ordinal), "VCH must never be registered in hangwatch_crash.c");
        assert(!crashC.Contains("AddVectoredExceptionHandler", StringComparison.Ordinal), "VEH must never be registered in hangwatch_crash.c");

        // GpuProbeRunner encodes generation tag & LoopbackServer enforces mutual exclusion
        string gpuCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"), Encoding.UTF8);
        assert(gpuCs.Contains("GpuEvtGenShift", StringComparison.Ordinal) && gpuCs.Contains("<< GpuEvtGenShift", StringComparison.Ordinal) && gpuCs.Contains("OdtGpu_StartProbe", StringComparison.Ordinal),
            "GpuProbeRunner must encode OdtGpu_StartProbe generation tag into IssuePluginEvent IDs");

        string srvCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"), Encoding.UTF8);
        assert(srvCs.Contains("/il2cpp/resolve", StringComparison.Ordinal) && srvCs.Contains("Il2CppSymbolResolver.ResolveBatch", StringComparison.Ordinal),
            "LoopbackServer must wire /jit/resolve and /il2cpp/resolve to Il2CppSymbolResolver");
        assert(srvCs.Contains("Benchmark is active; wait for it to finish or abort before starting a GPU probe.", StringComparison.Ordinal)
            && srvCs.Contains("Surgical Harmony probe is active; wait for it to finish before starting a GPU probe.", StringComparison.Ordinal),
            "LoopbackServer /gpuprobe/run must enforce mutual exclusion with BenchRunner and SurgicalProbeRunner");

        // SessionHeartbeat header matches 17 columns parsed by CaptureStore.ReadHeartbeat
        string hbCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SessionHeartbeat.cs"), Encoding.UTF8);
        assert(hbCs.Contains("utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total", StringComparison.Ordinal),
            "SessionHeartbeat CSV header drifted from 17-column CaptureStore schema");
    }

    private static void TestLiveCaptureRegressions(string modRoot, Action<bool, string> assert)
    {
        // 1. LiveOrchestrator WPR profiles must match tools/eft_cpu.wprp (lean ODT_EFT_CPU + opt-in ODT_EFT_DEEP)
        string wprp = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        string orchCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Orchestration", "LiveOrchestrator.cs"), Encoding.UTF8);
        assert(wprp.Contains("Name=\"ODT_EFT_CPU\"", StringComparison.Ordinal), "eft_cpu.wprp must declare Profile Name=\"ODT_EFT_CPU\"");
        assert(wprp.Contains("Name=\"ODT_EFT_DEEP\"", StringComparison.Ordinal), "eft_cpu.wprp must declare Profile Name=\"ODT_EFT_DEEP\"");
        assert(wprp.Contains("Value=\"DiskIO\"", StringComparison.Ordinal) &&
               wprp.Contains("Value=\"FileIO\"", StringComparison.Ordinal) &&
               wprp.Contains("Value=\"HardFaults\"", StringComparison.Ordinal) &&
               wprp.Contains("Value=\"VirtualAllocation\"", StringComparison.Ordinal) &&
               wprp.Contains("Microsoft-Windows-Kernel-Processor-Power", StringComparison.Ordinal) &&
               wprp.Contains("Microsoft-Windows-Kernel-Power", StringComparison.Ordinal) &&
               wprp.Contains("<CaptureStateOnSave>", StringComparison.Ordinal),
            "eft_cpu.wprp ODT_EFT_DEEP must include DiskIO/FileIO/HardFaults/VirtualAllocation and Kernel-Processor-Power/Kernel-Power CaptureStateOnSave");
        assert(LiveOrchestrator.ResolveWprProfileName(null) == "ODT_EFT_CPU" &&
               LiveOrchestrator.ResolveWprProfileName("cpu") == "ODT_EFT_CPU" &&
               LiveOrchestrator.ResolveWprProfileName("ODT_EFT_CPU") == "ODT_EFT_CPU" &&
               LiveOrchestrator.ResolveWprProfileName("deep") == "ODT_EFT_DEEP" &&
               LiveOrchestrator.ResolveWprProfileName("ODT_EFT_DEEP") == "ODT_EFT_DEEP" &&
               LiveOrchestrator.ResolveWprProfileName("invalid_profile") == null,
            "LiveOrchestrator.ResolveWprProfileName must map cpu/deep and reject unknown profiles");
        assert(orchCs.Contains("!{resolvedWprProfile}\\\"", StringComparison.Ordinal) && !orchCs.Contains("!EftCpuProfile", StringComparison.Ordinal),
            "LiveOrchestrator must invoke WPR with resolved profile name matching eft_cpu.wprp");
        assert(orchCs.Contains("\"mods\"", StringComparison.Ordinal) && orchCs.Contains("\"harmony\"", StringComparison.Ordinal) && orchCs.Contains("\"configs\"", StringComparison.Ordinal),
            "LiveOrchestrator.RunCapture must collect mods, harmony, and configs snapshots alongside perf domains");

        // 2. GpuProbeRunner & hangwatch_gpu.c MaxPasses parity (160) + idempotent buffer patching + MonoMod caller skip
        string gpuC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_gpu.c"), Encoding.UTF8);
        string gpuCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"), Encoding.UTF8);
        assert(gpuC.Contains("#define GPU_MAX_PASSES        160", StringComparison.Ordinal), "hangwatch_gpu.c GPU_MAX_PASSES must be 160");
        assert(gpuCs.Contains("MaxPasses = 160", StringComparison.Ordinal), "GpuProbeRunner.MaxPasses must match native 160");
        assert(gpuCs.Contains("PatchedBufferMethods", StringComparison.Ordinal) && gpuCs.Contains("HasOwnHarmonyPatch", StringComparison.Ordinal),
            "GpuProbeRunner must guard InternalCall buffer hooks against multi-run Harmony detour stacking");
        assert(gpuCs.Contains("ShouldSkipManagedCallerFrame", StringComparison.Ordinal) && gpuCs.Contains("MonoMod", StringComparison.Ordinal) && gpuCs.Contains("DynamicMethodDefinition", StringComparison.Ordinal),
            "GpuProbeRunner must skip MonoMod/DynamicMethodDefinition wrapper frames when attributing ComputeBuffer callers");

        // 3. SessionRaidLedger gates load timer on actual raid loading screens (never menu/stash idle time)
        string ledgerCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SessionRaidLedger.cs"), Encoding.UTF8);
        assert(ledgerCs.Contains("IsRaidLoadingScreen", StringComparison.Ordinal) && ledgerCs.Contains("IsIdleMenuOrHideoutScreen", StringComparison.Ordinal) && ledgerCs.Contains("_inRaidLoadPhase", StringComparison.Ordinal),
            "SessionRaidLedger must gate load_sec on raid loading screens rather than menu backdrop scenes");

        // 4. Slim SPT 5.0 LeakWatchdogDomain walks static fields of CoreCLR plugins for retained Il2CppObjectBase raid wrappers
        string leakCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        assert(leakCs.Contains("Il2CppObjectBase", StringComparison.Ordinal) && leakCs.Contains("BindingFlags.DeclaredOnly", StringComparison.Ordinal),
            "LeakWatchdogDomain must scan declared static fields of CoreCLR plugins for retained Il2CppObjectBase raid wrappers");

        // 5. CaptureStore reads process_private_bytes_mb from MemoryDiagDomain AND flat /status system + captured_at_utc
        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_capreg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tmp, "snapshots"));
        try
        {
            File.WriteAllText(Path.Combine(tmp, "status.json"), """
            {
              "captured_at_utc": "2026-12-13T17:14:21Z",
              "version": "2.0.0",
              "map": "TarkovStreets",
              "in_raid": true,
              "system": {
                "app_version": "0.16.9.40743",
                "unity_version": "2022.3.43f1",
                "cpu": "Ryzen 7 9800X3D",
                "cpu_cores": 16,
                "gpu": "RTX 4080 SUPER",
                "gpu_vram_mb": 16045,
                "system_ram_mb": 65536
              }
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(tmp, "snapshots", "memory.json"), """
            {
              "managed_and_native": {
                "process_private_bytes_mb": 37222.5,
                "process_working_set_mb": 23468.9,
                "mono_used_mb": 5052.1
              },
              "gc": { "mode": "Disabled" }
            }
            """, Encoding.UTF8);
            using var cap = CaptureHandle.Open(tmp);
            var sum = cap.BuildSummary();
            assert(sum.System.CapturedUtc == "2026-12-13T17:14:21Z", $"Expected captured_at_utc from flat /status, got '{sum.System.CapturedUtc}'");
            assert(sum.System.EftVersion == "0.16.9.40743" && sum.System.UnityVersion == "2022.3.43f1", "Expected EFT/Unity version from flat /status.system");
            assert(sum.System.Cpu == "Ryzen 7 9800X3D" && sum.System.GpuVramMb == 16045 && sum.System.SystemRamMb == 65536, "Expected hardware fields from flat /status.system");
            assert(sum.Memory.ProcessPrivateMb.HasValue && Math.Abs(sum.Memory.ProcessPrivateMb.Value - 37222.5) < 0.1,
                $"Expected process_private_bytes_mb=37222.5, got {sum.Memory.ProcessPrivateMb}");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestV202ForensicsAndClientFixes(string modRoot, Action<bool, string> assert)
    {
        // 1. Waits: streaming CSwitch + ReadyThread parsing, sub-ms lock storm Top Wakers, cswitch -thread, window math
        var dumperLines = new List<string>
        {
            "CSwitch, TimeStamp, New Process Name ( PID), New TID, NPri, NQnt, TmSinceLast, WaitTime, Old Process Name ( PID), Old TID, OPri, OQnt, OldState, Wait Reason"
        };
        long ts = 5_000_000;
        for (int i = 0; i < 50; i++)
        {
            // 50x 100us sub-ms waits woken by TID 18140 -> 5.0 ms total, zero individual gaps >= 5ms
            dumperLines.Add($"CSwitch, {ts}, Idle (0), 0, 0, -1, 0, 0, EscapeFromTarkov.exe (30220), 30688, 15, -1, Waiting, UserRequest");
            dumperLines.Add($"ReadyThread, {ts + 80}, EscapeFromTarkov.exe (30220), 18140, EscapeFromTarkov.exe (30220), 30688, Unwait, 1, 2,");
            dumperLines.Add($"CSwitch, {ts + 100}, EscapeFromTarkov.exe (30220), 30688, 15, -1, 0, 100, Idle (0), 0, 0, -1, Running, Executive");
            ts += 1000;
        }
        // One 12.5 ms gap woken by TID 408
        dumperLines.Add($"CSwitch, {ts}, Idle (0), 0, 0, -1, 0, 0, EscapeFromTarkov.exe (30220), 30688, 15, -1, Waiting, UserRequest");
        dumperLines.Add($"ReadyThread, {ts + 12400}, EscapeFromTarkov.exe (30220), 408, EscapeFromTarkov.exe (30220), 30688, Unwait, 1, 2,");
        dumperLines.Add($"CSwitch, {ts + 12500}, EscapeFromTarkov.exe (30220), 30688, 15, -1, 0, 12500, Idle (0), 0, 0, -1, Running, Executive");

        var waitRes = WaitsAndExplainEngine.ParseWaitDumperLines(dumperLines, targetTid: 30688, minGapMs: 5.0, topN: 10);
        assert(waitRes.TotalIntervals == 51, $"Expected 51 off-CPU intervals, got {waitRes.TotalIntervals}");
        assert(waitRes.TopGaps.Count == 1 && Math.Abs(waitRes.TopGaps[0].DurationMs - 12.5) < 0.05 && waitRes.TopGaps[0].BlockingTid == 408,
            $"Expected 1 gap >= 5ms (12.5ms woken by TID 408), got {waitRes.TopGaps.Count}");
        var w18140 = waitRes.Wakers.FirstOrDefault(w => w.Tid == 18140);
        assert(w18140 != null && w18140.WakeCount == 50 && Math.Abs(w18140.TotalOffCpuMs - 5.0) < 0.05 && Math.Abs(w18140.AvgWaitUs - 100.0) < 1.0,
            "Sub-ms ReadyThread waker storm (50x 100us by TID 18140) must be aggregated in Top Wakers");

        var cswThreads = WaitsAndExplainEngine.ParseCswitchThreadLines(new[]
        {
            "     Time (us),     Process Name ( PID),   ThreadID",
            "     183868052,             Idle (   0),          0",
            "       3840865, EscapeFromTarkov.exe (30220),      18140",
            "      13385460, EscapeFromTarkov.exe (30220),      30688",
            "       9999999, EscapeFromTarkov.exe (99999),      55555"
        }, "EscapeFromTarkov", pidFilter: 30220);
        assert(cswThreads.Count == 2 && cswThreads[0].Tid == 30688 && cswThreads[1].Tid == 18140,
            $"ParseCswitchThreadLines should filter PID=30220 and rank TID 30688 first, got count={cswThreads.Count}");

        var winCentered = WaitsAndExplainEngine.ComputeSteadyStateWindow(15.0, 5.0);
        assert(winCentered.StartUs == 5_000_000 && winCentered.EndUs == 10_000_000, "Centered 5s window on 15s capture mismatch");
        var winFull = WaitsAndExplainEngine.ComputeSteadyStateWindow(15.0, 0.0);
        assert(!winFull.StartUs.HasValue && !winFull.EndUs.HasValue, "--window-sec 0 must select full trace");
        var winFallback = WaitsAndExplainEngine.ComputeSteadyStateWindow(0.0, 5.0);
        assert(winFallback.StartUs == 3_000_000 && winFallback.EndUs == 8_000_000, "Zero-duration fallback window must be 3000000..8000000 us");

        string waitsSrc = File.ReadAllText(Path.Combine(modRoot, "Host", "Forensics", "WaitsAndExplainEngine.cs"), Encoding.UTF8);
        assert(!waitsSrc.Contains("-symbols -a dumper", StringComparison.Ordinal),
            "xperf -a dumper must NOT pass -symbols (stalls >60s on large ETLs)");
        assert(!waitsSrc.Contains("-quiet -i ", StringComparison.Ordinal) && waitsSrc.Contains("-quiet -tle -i ", StringComparison.Ordinal),
            "All xperf invocations in WaitsAndExplainEngine must pass -quiet -tle so lost-event traces still parse");

        string mipSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        assert(mipSrc.Contains("ReadMinimumMipmapLevel(tex)", StringComparison.Ordinal) &&
               mipSrc.Contains("_minimumMipUnsupported", StringComparison.Ordinal) &&
               mipSrc.Contains("dlss_params_mip_bias", StringComparison.Ordinal) &&
               mipSrc.Contains("mip_map_bias", StringComparison.Ordinal),
            "MipStreamingDomain must guard stripped Unity 6 Texture2D.minimumMipmapLevel icall and expose DLSS/Texture mipMapBias stats");

        string rsSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderStackDomain.cs"), Encoding.UTF8);
        assert(!rsSrc.Contains("var legacyDs = FindLegacyDistantShadow(", StringComparison.Ordinal) &&
               rsSrc.Contains("rsDs == null ? FindLegacyDistantShadow(", StringComparison.Ordinal) &&
               rsSrc.Contains("FindFeature<ScreenSpaceReflections>", StringComparison.Ordinal) &&
               rsSrc.Contains("ssr_quality", StringComparison.Ordinal),
            "RenderStackDomain must skip FindLegacyDistantShadow when RenderStack.DistantShadows exists and read RenderStack SSR/SettingsManager");

        string coreSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CoreDomain.cs"), Encoding.UTF8);
        assert(coreSrc.Contains("SetShadowDistanceOverride", StringComparison.Ordinal) &&
               coreSrc.Contains("OnPreCullApplyShadowDistance", StringComparison.Ordinal),
            "CoreDomain must guard QualitySettings.shadowDistance mutations on Camera.onPreCull against EnvironmentManager.Update()");

        string gpuSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"), Encoding.UTF8);
        assert(gpuSrc.Contains("(EFT/IL2CPP native)", StringComparison.Ordinal),
            "GpuProbeRunner must label unresolved IL2CPP native callers cleanly");

        string memSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MemoryDiagDomain.cs"), Encoding.UTF8);
        assert(memSrc.Contains("poolLiveCached > 250000", StringComparison.Ordinal),
            "MemoryDiagDomain IL2CPP_OBJECT_POOL_HIGH threshold must be > 250000 to avoid transient post-scan false positives on Streets");

        string wprpBuf = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        assert(wprpBuf.Contains("SystemCollector_ODT_EFT\" Name=\"NT Kernel Logger\">\r\n      <BufferSize Value=\"1024\"/>\r\n      <Buffers Value=\"512\"/>", StringComparison.Ordinal) ||
               wprpBuf.Contains("SystemCollector_ODT_EFT\" Name=\"NT Kernel Logger\">\n      <BufferSize Value=\"1024\"/>\n      <Buffers Value=\"512\"/>", StringComparison.Ordinal),
            "SystemCollector_ODT_EFT must size Buffers >= 512 to avoid dropped events on 16-thread Streets traces");

        // 2 & 6. PresentMon CSV (with UTF-8 BOM + NA rows) in SUMMARY.md, diff, sql, and Explain empty-body fallback
        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_v202_" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(tmp, "capA");
        string dirB = Path.Combine(tmp, "capB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        try
        {
            File.WriteAllText(Path.Combine(dirA, "status.json"), "{\"pid\":30220,\"main_tid\":30688,\"map\":\"TarkovStreets\"}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirA, "frames.csv"),
                "qpc_ticks,frame,time_s,is_settle,dt_ms,stage_update_ms,stage_prelate_ms,stage_postlate_ms,stage_present_wait_ms,draw_calls,bots_alive,physics_bodies,gc_gen0_delta\n"
                + "100000,90654,688.70,0,8.50,1.0,1.0,5.5,1.2,3900,1,0,0\n"
                + "560900,90655,688.75,0,46.09,1.0,1.1,43.4,1.8,3905,1,0,0\n",
                Encoding.UTF8);
            // Dummy trace.etl so Explain points to `telem waits`
            File.WriteAllBytes(Path.Combine(dirA, "trace.etl"), new byte[] { 1, 2, 3, 4 });
            // UTF-8 WITH BOM + PresentMode with colon + NA row + CPU-bound timings
            string pmCsvA = "Application,PresentMode,MsBetweenPresents,MsCPUBusy,MsCPUWait,MsGPUBusy,MsGPUWait,MsGPUTime\n"
                + "EscapeFromTarkov.exe,Hardware: Independent Flip,NA,NA,NA,NA,NA,NA\n"
                + "EscapeFromTarkov.exe,Hardware: Independent Flip,8.50,8.40,0.08,6.30,2.20,8.50\n"
                + "EscapeFromTarkov.exe,Hardware: Independent Flip,9.00,8.90,0.09,6.40,2.60,9.00\n"
                + "EscapeFromTarkov.exe,Hardware: Independent Flip,10.00,9.80,0.10,6.50,3.50,10.00\n";
            File.WriteAllText(Path.Combine(dirA, "presentmon.csv"), pmCsvA, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            File.WriteAllText(Path.Combine(dirB, "status.json"), "{\"pid\":30220,\"main_tid\":30688,\"map\":\"TarkovStreets\"}", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirB, "frames.csv"),
                "qpc_ticks,frame,time_s,is_settle,dt_ms\n100000,1,0.0,0,6.5\n200000,2,0.1,0,6.5\n",
                Encoding.UTF8);
            string pmCsvB = "Application,MsBetweenPresents,MsCPUBusy,MsCPUWait,MsGPUBusy,MsGPUWait,MsGPUTime\n"
                + "EscapeFromTarkov.exe,6.50,6.40,0.05,6.20,0.30,6.50\n"
                + "EscapeFromTarkov.exe,6.60,6.50,0.05,6.30,0.30,6.60\n";
            File.WriteAllText(Path.Combine(dirB, "presentmon.csv"), pmCsvB, new UTF8Encoding(false));

            using var capA = CaptureHandle.Open(dirA);
            using var capB = CaptureHandle.Open(dirB);

            var align = WaitsAndExplainEngine.ReadEtwAlignment(capA);
            assert(align.MainTid == 30688, $"ReadEtwAlignment should read status.json main_tid=30688, got {align.MainTid}");
            assert(WaitsAndExplainEngine.ReadCapturePid(capA) == 30220, "ReadCapturePid should read status.json pid=30220");

            var sumA = capA.BuildSummary();
            assert(sumA.PresentMon != null && sumA.PresentMon.Frames == 3, $"Expected 3 valid PresentMon rows (NA skipped), got {sumA.PresentMon?.Frames}");
            assert(Math.Abs(sumA.PresentMon.CpuBusyP50Ms - 8.9) < 0.05 && sumA.PresentMon.BottleneckHint == "CPU-bound",
                $"Unexpected PresentMon summary: CPUBusy={sumA.PresentMon.CpuBusyP50Ms}, Hint='{sumA.PresentMon.BottleneckHint}'");

            string summaryMd = SummaryMarkdownRenderer.Render(sumA);
            assert(summaryMd.Contains("**PresentMon (3 presents)**", StringComparison.Ordinal) && summaryMd.Contains("CPUBusy=8.90 ms", StringComparison.Ordinal) && summaryMd.Contains("[CPU-bound]", StringComparison.Ordinal),
                $"SUMMARY.md missing PresentMon line:\n{summaryMd}");

            string diffMd = DiffEngine.RenderMarkdownDiff(capA, capB, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "perf" });
            assert(diffMd.Contains("PresentMon Present p50 (ms)", StringComparison.Ordinal) && diffMd.Contains("PresentMon CPUBusy p50 (ms)", StringComparison.Ordinal) && diffMd.Contains("PresentMon GPUBusy p50 (ms)", StringComparison.Ordinal),
                $"DiffEngine missing PresentMon rows:\n{diffMd}");

            if (!string.IsNullOrEmpty(HostPaths.FindDuckDbExe()))
            {
                string sqlOut = WaitsAndExplainEngine.RunSql(capA, "SELECT COUNT(MsCPUBusy) AS n, ROUND(MEDIAN(MsCPUBusy), 2) AS med_cpu FROM presentmon", showSchema: false, asJson: true);
                assert(sqlOut.Contains("8.9", StringComparison.Ordinal) && sqlOut.Contains("\"n\":3", StringComparison.Ordinal),
                    $"telem sql failed to query numeric presentmon columns:\n{sqlOut}");
            }

            string explainMd = WaitsAndExplainEngine.ExplainSpikes(capA, topN: 3, minMs: 30.0);
            assert(explainMd.Contains("| PostLate |", StringComparison.Ordinal), $"Explain table should classify PostLate spike:\n{explainMd}");
            assert(explainMd.Contains("No concurrent event", StringComparison.Ordinal) && explainMd.Contains("telem waits capA --frame 90655", StringComparison.Ordinal) && explainMd.Contains("PresentMon Capture Median", StringComparison.Ordinal),
                $"Explain empty-body fallback missing pointer/PresentMon:\n{explainMd}");

            // 3. ETW Butterfly HTML parsing, live /jit/resolve parsing, writer + QueryButterfly threads & JIT sections
            string sampleHtml = """
            <html><body>
            <a id='TblME'><h2>Modules by Exclusive Hits</h2></a><table><tbody>
            <tr><td><p><a id='ME1'>UnityPlayer.dll</a></p></td><td>600</td><td>60.00%</td></tr>
            <tr><td><p><a id='ME2'>***unknown***</a></p></td><td>400</td><td>40.00%</td></tr>
            </tbody></table>
            <a id='TblMI'><h2>Modules by UniInclusive Hits</h2></a><table><tbody>
            <tr><td><p>UnityPlayer.dll</p></td><td>900</td><td>90.00%</td></tr>
            </tbody></table>
            <a id='TblSI'><h2>Functions by UniInclusive Hits</h2></a><table><tbody>
            <tr><td><a>UnityPlayer.dll</a>!<a>PlayerLoop</a></td><td>900</td><td>90.00%</td><td>5</td><td>0x01000000</td></tr>
            <tr><td><a>UnityPlayer.dll</a>!***unknown***</td><td>200</td><td>20.00%</td><td>200</td><td>0x014dc906</td></tr>
            <tr><td><a>UnityPlayer.dll</a>!***unknown***</td><td>100</td><td>10.00%</td><td>100</td><td>0x0143aeb4</td></tr>
            </tbody></table>
            <a id='TblSE'><h2>Functions by Exclusive Hits</h2></a><table><tbody>
            <tr><td><a>UnityPlayer.dll</a>!***unknown***</td><td>200</td><td>20.00%</td><td>200</td><td>0x014dc906</td></tr>
            <tr><td><a>UnityPlayer.dll</a>!***unknown***</td><td>100</td><td>10.00%</td><td>100</td><td>0x0143aeb4</td></tr>
            </tbody></table>
            <a id='TblSN'><h2>Functions by Multi-Inclusive Hits with Callers and Callees</h2></a><table><tbody>
            <tr><td><a>UnityPlayer.dll</a>!PlayerLoop</td><td>900</td><td>90.00%</td><td></td><td>5</td><td>0x01000000</td></tr>
            <tr class='fi'><td>&nbsp;***itself***</td><td>5</td><td>0.50%</td><td>0.55%</td><td></td></tr>
            <tr class='fd'><td>&nbsp;--&gt; <a>UnityPlayer.dll</a>!<a>ExecutePlayerLoop</a></td><td>895</td><td>89.50%</td><td>99.44%</td><td></td></tr>
            <tr class='fu'><td>&nbsp;&lt;-- <a>UnityPlayer.dll</a>!<a>PerformMainLoop</a></td><td>900</td><td>90.00%</td><td>100.00%</td><td></td></tr>
            </tbody></table>
            </body></html>
            """;
            var parsedBf = WaitsAndExplainEngine.ParseXperfButterflyHtml(sampleHtml);
            assert(parsedBf.ModulesExcl.Count == 2 && Math.Abs(parsedBf.TotalSamples - 1000) < 0.1, "ParseXperfButterflyHtml failed TblME");
            assert(parsedBf.Functions.Count == 3 && parsedBf.Functions[0].Callers.Count == 1 && parsedBf.Functions[0].Callees.Count == 1,
                $"ParseXperfButterflyHtml must preserve distinct stripped UnityPlayer RVAs (expected 3 funcs, got {parsedBf.Functions.Count})");
            assert(parsedBf.FunctionsExcl.Count == 2 && parsedBf.FunctionsExcl[0].Name == "UnityPlayer.dll!+0x14DC906" && parsedBf.FunctionsExcl[1].Name == "UnityPlayer.dll!+0x143AEB4",
                "ParseXperfButterflyHtml must parse TblSE with per-RVA disambiguation");
            assert(parsedBf.Functions[0].Callers[0].Name == "UnityPlayer.dll!PerformMainLoop" && parsedBf.Functions[0].Callees[0].Name == "UnityPlayer.dll!ExecutePlayerLoop",
                "ParseXperfButterflyHtml stripped <-- / --> incorrectly");

            var jitResMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var jitAsmMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            LiveOrchestrator.ParseJitResolveResponse(
                "{\"ok\":true,\"data\":{\"Requested\":2,\"Found\":2,\"Resolved\":{\"0x1\":\"EFT.Player:Tick\",\"0x2\":\"NativeCave!EngineFixes:CaveA\"},\"Assemblies\":{\"0x1\":\"Assembly-CSharp\",\"0x2\":\"ODT-EngineFixes\"}}}",
                jitResMap,
                jitAsmMap);
            assert(jitResMap["0x1"] == "EFT.Player:Tick" && jitAsmMap["0x2"] == "ODT-EngineFixes",
                "ParseJitResolveResponse must parse PascalCase Resolved & Assemblies inside data envelope");

            string bfPath = Path.Combine(dirA, "etw_butterfly.json");
            WaitsAndExplainEngine.WriteButterflyJson(
                bfPath,
                pid: 30220,
                mainTid: 30688,
                totalMainSamples: 1000,
                jitResolvedCount: 2,
                jitRequestedCount: 2,
                threads: cswThreads,
                modulesExcl: parsedBf.ModulesExcl,
                modulesIncl: parsedBf.ModulesIncl,
                topInclusive: parsedBf.Functions,
                topJitExclusive: new List<ButterflyFunctionEntry>
                {
                    new() { Name = "NativeCave:ODT-EngineFixes!EngineFixes:CaveA", Module = "NativeCave:ODT-EngineFixes", Symbol = "EngineFixes:CaveA", Exclusive = 120, Inclusive = 120, Pct = 12.0 }
                });
            string bfMd = WaitsAndExplainEngine.QueryButterfly(capA, null, null, callers: true, callees: true);
            assert(bfMd.Contains("Top Process Threads (CSwitch CPU)", StringComparison.Ordinal) && bfMd.Contains("30688", StringComparison.Ordinal) && bfMd.Contains("MainThread", StringComparison.Ordinal),
                $"QueryButterfly missing threads section:\n{bfMd}");
            assert(bfMd.Contains("EngineFixes:CaveA", StringComparison.Ordinal) && bfMd.Contains("PerformMainLoop (900", StringComparison.Ordinal),
                $"QueryButterfly missing JIT/cave hotspots or callers:\n{bfMd}");

            // 3b. Two-pass TblSN SN-anchor resolution for stripped native callers/callees + duplicate (trimmed) merge
            string snAnchorHtml = """
            <html><body>
            <a id='TblME'><h2>Modules by Exclusive Hits</h2></a><table><tbody>
            <tr><td><p><a id='ME1'>UnityPlayer.dll</a></p></td><td>500</td><td>100.00%</td></tr>
            </tbody></table>
            <a id='TblSN'><h2>Functions by Multi-Inclusive Hits</h2></a><table><tbody>
            <tr><td><a id='#SN1000' href='#MI1'>UnityPlayer.dll</a>!***unknown***</td><td>400</td><td>80.00%</td><td></td><td>0</td><td>0x00cf319f</td><td>0x00cf319f</td><td>0x0</td></tr>
            <tr><tr class='fd'><td>&nbsp;--&gt; <a href='#MI1'>UnityPlayer.dll</a>!<a href='#SN2000'>***unknown***</a></td><td>368</td><td>73.60%</td><td>92.00%</td><td></td><td></td><td></td><td></td></tr>
            <tr><td><a id='#SN2000' href='#MI1'>UnityPlayer.dll</a>!***unknown***</td><td>368</td><td>73.60%</td><td></td><td>0</td><td>0x00cc0d98</td><td>0x00cc0d98</td><td>0x0</td></tr>
            <tr><tr class='fu'><td>&nbsp;&lt;-- <a href='#MI1'>UnityPlayer.dll</a>!<a href='#SN1000'>***unknown***</a></td><td>368</td><td>73.60%</td><td>100.00%</td><td></td><td></td><td></td><td></td></tr>
            <tr><tr class='fd'><td>&nbsp;--&gt; <a href='#MI1'>UnityPlayer.dll</a>!<a href='#SN3000'>***unknown***</a></td><td>231</td><td>46.20%</td><td>62.77%</td><td></td><td></td><td></td><td></td></tr>
            <tr><tr class='fd'><td>&nbsp;--&gt; <a href='#MI1'>UnityPlayer.dll</a>!<a href='#SN4000'>***unknown***</a></td><td>118</td><td>23.60%</td><td>32.07%</td><td></td><td></td><td></td><td></td></tr>
            <tr><tr class='fd'><td>&nbsp;--&gt; <a href='#MI1'>UnityPlayer.dll</a>!***unknown*** (trimmed)</td><td>4</td><td>0.80%</td><td>1.09%</td><td></td><td></td><td></td><td></td></tr>
            <tr><tr class='fd'><td>&nbsp;--&gt; <a href='#MI1'>UnityPlayer.dll</a>!***unknown*** (trimmed)</td><td>2</td><td>0.40%</td><td>0.54%</td><td></td><td></td><td></td><td></td></tr>
            <tr><td><a id='#SN3000' href='#MI1'>UnityPlayer.dll</a>!***unknown***</td><td>231</td><td>46.20%</td><td></td><td>231</td><td>0x00499f87</td><td>0x00499f87</td><td>0x0</td></tr>
            <tr><td><a id='#SN4000' href='#MI1'>UnityPlayer.dll</a>!***unknown***</td><td>118</td><td>23.60%</td><td></td><td>118</td><td>0x0049a040</td><td>0x0049a040</td><td>0x0</td></tr>
            </tbody></table>
            </body></html>
            """;
            var parsedSn = WaitsAndExplainEngine.ParseXperfButterflyHtml(snAnchorHtml);
            var fnCc0d = parsedSn.Functions.FirstOrDefault(f => f.Name == "UnityPlayer.dll!+0xCC0D98");
            assert(fnCc0d != null, "Expected UnityPlayer.dll!+0xCC0D98 from SN-anchored TblSN");
            assert(fnCc0d.Callers.Count == 1 && fnCc0d.Callers[0].Name == "UnityPlayer.dll!+0xCF319F",
                $"Expected resolved caller UnityPlayer.dll!+0xCF319F, got '{fnCc0d.Callers.FirstOrDefault()?.Name}'");
            assert(fnCc0d.Callees.Count == 3
                && fnCc0d.Callees[0].Name == "UnityPlayer.dll!+0x499F87"
                && fnCc0d.Callees[1].Name == "UnityPlayer.dll!+0x49A040"
                && fnCc0d.Callees[2].Name == "UnityPlayer.dll!***unknown*** (trimmed)"
                && Math.Abs(fnCc0d.Callees[2].Hits - 6.0) < 0.01,
                $"Expected resolved callees + merged (trimmed) sum=6, got {string.Join(", ", fnCc0d.Callees.Select(c => $"{c.Name}:{c.Hits}"))}");

            // 3c. Multi-thread SampledProfile aggregation & Markdown renderer (--tid workers / --tid all)
            string[] mtLines =
            {
                "SampledProfile, 1000, EscapeFromTarkov.exe (8944), 100, 0x00007ff000100120, 0, EscapeFromTarkov.exe!0x1, UnityPlayer.dll!0x00007ff000100120, 10, Unbatched",
                "SampledProfile, 1010, EscapeFromTarkov.exe (8944), 200, 0x00007ff000200040, 1, UnityPlayer.dll!0x2, UnityPlayer.dll!0x00007ff000200040, 8, Unbatched",
                "SampledProfile, 1020, EscapeFromTarkov.exe (8944), 301, 0x00007ff100000050, 2, UnityPlayer.dll!0x3, \"Unknown\"!0x00007ff100000050, 5, Unbatched",
                "SampledProfile, 1030, EscapeFromTarkov.exe (8944), 302, 0x00007ff100000060, 3, UnityPlayer.dll!0x3, \"Unknown\"!0x00007ff100000060, 7, Unbatched",
                "SampledProfile, 1040, EscapeFromTarkov.exe (8944), 303, 0x00007ff900010020, 4, nvwgf2umx.dll!0x4, nvwgf2umx.dll!0x00007ff900010020, 4, Unbatched",
                "SampledProfile, 1050, wpr.exe (9999), 777, 0x00007ff900010020, 5, wpr.exe!0x5, ntoskrnl.exe!KiIdleLoop, 99, Unbatched"
            };
            var mtCaves = new List<(ulong Start, ulong End, string Name)> { (0x00007ff100000000UL, 0x00007ff100001000UL, "worker_simd_cave") };
            var mtThreads = new List<EtwThreadCpuEntry>
            {
                new() { Pid = 8944, Tid = 100, CpuMs = 500.0, PctOfProcess = 40.0 },
                new() { Pid = 8944, Tid = 200, CpuMs = 300.0, PctOfProcess = 24.0 },
                new() { Pid = 8944, Tid = 301, CpuMs = 150.0, PctOfProcess = 12.0 },
                new() { Pid = 8944, Tid = 302, CpuMs = 200.0, PctOfProcess = 16.0 },
                new() { Pid = 8944, Tid = 303, CpuMs = 100.0, PctOfProcess = 8.0 }
            };
            var workersAgg = WaitsAndExplainEngine.AggregateSampledProfileLines(
                mtLines,
                (tid, _, rowPid) => rowPid == 8944 && tid != 100 && tid != 200,
                upBase: 0x00007ff000000000UL, upEnd: 0x00007ff002000000UL,
                gaBase: 0, gaEnd: 0,
                mtCaves,
                trackPerSymbolThreads: true);
            assert(workersAgg.TotalSamples == 16 && workersAgg.PerTidSamples.Count == 3 && !workersAgg.PerTidSamples.ContainsKey(100) && !workersAgg.PerTidSamples.ContainsKey(200),
                $"Workers aggregation mismatch: total={workersAgg.TotalSamples}, tids={workersAgg.PerTidSamples.Count}");
            assert(workersAgg.SymbolCounts[("NativeCaves", "worker_simd_cave")] == 12 && workersAgg.SymbolTids[("NativeCaves", "worker_simd_cave")].Count == 2,
                "Expected NativeCaves!worker_simd_cave to aggregate 12 samples across 2 worker threads");
            string workersMd = WaitsAndExplainEngine.RenderMultiThreadProfileMarkdown(
                "cap_mt", "All Worker Threads", isMultiThread: true, frameCountRaw: 100, mainTid: 100, renderTid: 200,
                mtThreads, new HashSet<int> { 301, 302, 303 }, workersAgg, null, null, 20);
            assert(workersMd.Contains("Per-Thread CPU & Sample Breakdown", StringComparison.Ordinal)
                && workersMd.Contains("Worker (nvwgf2umx.dll)", StringComparison.Ordinal)
                && workersMd.Contains("Total Process CPU", StringComparison.Ordinal)
                && workersMd.Contains("`NativeCaves!worker_simd_cave` | 12 | 0.120 | 75.00% | 2 |", StringComparison.Ordinal),
                $"Unexpected workers markdown:\n{workersMd}");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }

        // 4 & 5. Client source invariants: real app_version via FileVersionInfo, main_tid in status, JitResolver Assemblies exposed, LeakWatchdog 1-slot fast path
        string pluginCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        assert(pluginCs.Contains("GetCurrentThreadId", StringComparison.Ordinal) && pluginCs.Contains("main_tid = mainTid", StringComparison.Ordinal),
            "Plugin.cs must cache Win32 GetCurrentThreadId and emit main_tid in BuildStatus()");
        assert(pluginCs.Contains("FileVersionInfo.GetVersionInfo", StringComparison.Ordinal) && !pluginCs.Contains("app_version = Application.version", StringComparison.Ordinal),
            "Plugin.cs must resolve real exe version via FileVersionInfo instead of raw Application.version");

        string bundlerCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        assert(bundlerCs.Contains("app_version = Plugin.GetAppVersion()", StringComparison.Ordinal) && !bundlerCs.Contains("app_version = Application.version", StringComparison.Ordinal),
            "ReplaySnapshotBundler.cs must use Plugin.GetAppVersion() for app_version");

        string symCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "Il2CppSymbolResolver.cs"), Encoding.UTF8);
        assert(symCs.Contains("public Dictionary<string, string> Assemblies", StringComparison.Ordinal)
            && !symCs.Contains("[JsonIgnore]", StringComparison.Ordinal)
            && !symCs.Contains("[Newtonsoft.Json.JsonIgnore]", StringComparison.Ordinal),
            "Il2CppSymbolResolver.ResolveResult.Assemblies must be serialized over /jit/resolve");

        string errCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "ErrorWatchdogDomain.cs"), Encoding.UTF8);
        assert(errCs.Contains("OnUnityLogMessage", StringComparison.Ordinal) && errCs.Contains("OnBepInExLog", StringComparison.Ordinal),
            "ErrorWatchdogDomain must handle Unity and BepInEx log errors");

        // 7. Bench --validate --file fix, BattleUI guard, bracketed deltas + confounds, ModulePatch PauseAI, compact /status probe summary
        string progCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Program.cs"), Encoding.UTF8);
        assert(progCs.Contains("string fileArg = GetOpt(args, \"--file\");", StringComparison.Ordinal)
            && progCs.Contains("Spec file not found:", StringComparison.Ordinal)
            && progCs.Contains("--allow-ui", StringComparison.Ordinal),
            "Program.cs bench --validate must honor --file first and wire --allow-ui");

        string botsCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "BotsDomain.cs"), Encoding.UTF8);
        assert(botsCs.Contains("BotOwnerUpdateManualPausePatch : ModulePatch", StringComparison.Ordinal)
            && botsCs.Contains("BotOwnerFixedUpdatePausePatch : ModulePatch", StringComparison.Ordinal)
            && botsCs.Contains("AiCoreControllerUpdatePausePatch : ModulePatch", StringComparison.Ordinal),
            "BotsDomain.SetAiPaused must use SPT 5.0 ModulePatch subclasses for BotOwner and AICoreController");

        string probeCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SurgicalProbeRunner.cs"), Encoding.UTF8);
        assert(probeCs.Contains("GetStatusSummary()", StringComparison.Ordinal)
            && probeCs.Contains("full_endpoint = \"/probe/status\"", StringComparison.Ordinal)
            && pluginCs.Contains("probe = _probes.GetStatusSummary()", StringComparison.Ordinal),
            "Plugin.BuildStatus must use compact SurgicalProbeRunner.GetStatusSummary()");

        string benchTmp = Path.Combine(Path.GetTempPath(), "odt_telem_bench_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(benchTmp);
        try
        {
            File.WriteAllText(Path.Combine(benchTmp, "phases.json"), """
            {
              "phases": [
                { "Index": 0, "Name": "Base_0", "IsBaseline": true },
                { "Index": 1, "Name": "Test_OFF", "IsBaseline": false },
                { "Index": 2, "Name": "Base_1", "IsBaseline": true }
              ]
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(benchTmp, "events.jsonl"),
                "{\"qpc_ticks\":100,\"type\":\"screen_change\",\"source\":\"ui\",\"data\":{\"from\":\"BattleUI\",\"to\":\"Inventory\"}}\n",
                Encoding.UTF8);
            var sbCsv = new StringBuilder();
            sbCsv.AppendLine("qpc_ticks,frame,time_s,phase_idx,is_settle,dt_ms,main_thread_ms,draw_calls,setpass,shadow_casters,batches,skinned_meshes,cam_count,main_total_ms,main_cull_ms,main_draw_ms,optic_total_ms,optic_cull_ms,optic_draw_ms,other_cams_ms,stage_early_ms,stage_fixed_ms,stage_update_ms,stage_prelate_ms,stage_postlate_ms,gc_gen0_delta,mono_heap_mb,gc_mode,is_scoped,cam_turn_deg,pos_x,pos_y,pos_z,yaw,pitch,sun_alt,clouds,fog,rain,sun_intensity,sun_shadows,shadow_cascades,shadow_dist,lod_bias,indoor,bots_alive,bots_active,bots_combat,bots_visible,bots_30m,bots_80m,bots_loading,bots_delayed,ragdolls_active,animators_active,smoothie_lod_skipped,distant_shadow_rem,render_thread_ms,stage_present_wait_ms,vram_local_mb,vram_nonlocal_mb,vram_budget_mb,gpu_util_pct,gpu_clock_mhz,gpu_temp_c,gpu_throttle_mask,physics_bodies,physics_sim_active,bots_dormant,first_chance_exc_rate");
            void AddPhase(int pIdx, double dt, double upd, int bots, int cbt, int phys)
            {
                for (int k = 0; k < 5; k++)
                    sbCsv.AppendLine($"{1000 + pIdx * 100 + k},{pIdx * 10 + k},{(pIdx * 5 + k * 0.01):F3},{pIdx},0,{dt:F3},{dt:F3},3000,500,100,200,20,1,2,1,1,0,0,0,0,0.1,0.2,{upd:F3},2.0,3.0,0,4000,1,0,0,0,0,0,0,0,40,0,0,0,1,2,1,30,3,0,{bots},{bots},{cbt},2,0,0,0,0,0,{bots},0,0,0,0.5,4000,50,15000,45,2800,60,0,1,{phys},0,0");
            }
            AddPhase(0, 10.0, 4.0, 20, 2, 0);
            AddPhase(1, 12.0, 5.5, 22, 6, 1);
            AddPhase(2, 10.0, 4.0, 20, 2, 0);
            File.WriteAllText(Path.Combine(benchTmp, "frames.csv"), sbCsv.ToString(), Encoding.UTF8);

            string benchMd = LiveOrchestrator.AnalyzeBenchCapture(benchTmp, asJson: false);
            assert(benchMd.Contains("## Bracketed Deltas (Test - Flanking Baseline Avg)", StringComparison.Ordinal)
                && benchMd.Contains("`Test_OFF`", StringComparison.Ordinal)
                && benchMd.Contains("+2.000 ms", StringComparison.Ordinal)
                && benchMd.Contains("+1.500 ms", StringComparison.Ordinal)
                && benchMd.Contains("SCREEN_CHANGE_CONFOUND", StringComparison.Ordinal)
                && benchMd.Contains("BOT_DRIFT_CONFOUND", StringComparison.Ordinal)
                && benchMd.Contains("PHYSICS_SIM_DRIFT", StringComparison.Ordinal),
                $"AnalyzeBenchCapture Markdown missing expected deltas/confounds:\n{benchMd}");

            string benchJs = LiveOrchestrator.AnalyzeBenchCapture(benchTmp, asJson: true);
            assert(benchJs.Contains("\"screen_change_confound\": true", StringComparison.Ordinal)
                && benchJs.Contains("\"bot_drift_confound\": true", StringComparison.Ordinal)
                && benchJs.Contains("\"physics_sim_drift_confound\": true", StringComparison.Ordinal)
                && benchJs.Contains("\"delta_p50_ms\":2.000", StringComparison.Ordinal)
                && benchJs.Contains("\"delta_update_ms\":1.500", StringComparison.Ordinal),
                $"AnalyzeBenchCapture JSON missing expected fields:\n{benchJs}");
        }
        finally
        {
            try { Directory.Delete(benchTmp, recursive: true); } catch { }
        }

        // 2.0.3 polish checks: unclean-exit crash fallback, BattleUI vs TimeHasCome/menu hang split, and Client source invariants
        string sampleBb = "{\"pid\":4242,\"start_utc\":\"2026-12-21T11:15:00Z\",\"phase\":\"raid\",\"active_plugin\":\"ODT-EngineFixes\",\"screen_type\":\"BattleUI\",\"in_raid\":true,\"is_loading\":false,\"last_frame\":12345,\"breadcrumbs\":[\"init\",\"raid_start\"]}";
        var unclean = OdtTelemetry.Host.Program.BuildUncleanExitCrashRecord(sampleBb, out string prevTail, "line1\n[Error] boom\nlast_line\n");
        assert(unclean.ExceptionCodeHex == "UNCLEAN_EXIT" && unclean.Pid == 4242 && unclean.Phase == "raid" && unclean.ActivePlugin == "ODT-EngineFixes",
            "BuildUncleanExitCrashRecord must parse blackbox fields cleanly");
        assert(unclean.RipRegionKind.Contains("screen=BattleUI") && unclean.BlackBoxBreadcrumbs.Count == 2,
            "BuildUncleanExitCrashRecord must capture screen metadata and breadcrumbs");
        assert(prevTail != null && prevTail.Contains("[Error] boom") && prevTail.Contains("last_line"),
            "BuildUncleanExitCrashRecord must extract Player-prev.log tail");

        string hangTmp = Path.Combine(Path.GetTempPath(), "odt_telem_hangsplit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(hangTmp, "snapshots"));
        try
        {
            File.WriteAllText(Path.Combine(hangTmp, "snapshots", "hangs.json"), """
            {
              "total_freezes": 3,
              "total_hitches": 5,
              "total_bursts": 0,
              "events": [
                { "kind": "freeze", "context": "raid", "screen_type": "TimeHasCome", "duration_ms": 2500.0, "frame": 100 },
                { "kind": "freeze", "context": "menu_transition", "screen_type": "MainMenu", "duration_ms": 2100.0, "frame": 50 },
                { "kind": "freeze", "context": "raid", "screen_type": "BattleUI", "duration_ms": 3000.0, "frame": 200 },
                { "kind": "hitch", "context": "menu", "screen_type": "MainMenu", "duration_ms": 400.0, "frame": 10 },
                { "kind": "hitch", "context": "raid", "screen_type": "TimeHasCome", "duration_ms": 600.0, "frame": 101 },
                { "kind": "hitch", "context": "raid", "screen_type": "FinalCountdown", "duration_ms": 350.0, "frame": 105 },
                { "kind": "hitch", "context": "raid", "screen_type": "BattleUI", "duration_ms": 500.0, "frame": 210 },
                { "kind": "hitch", "context": "raid", "screen_type": "BattleUI", "duration_ms": 700.0, "frame": 220 }
              ]
            }
            """, Encoding.UTF8);
            using var hCap = CaptureHandle.Open(hangTmp);
            var hSum = hCap.BuildSummary();
            assert(hSum.GameplayFreezes == 1 && hSum.LoadingStalls == 2,
                $"Expected 1 gameplay freeze + 2 load/menu stalls, got {hSum.GameplayFreezes} / {hSum.LoadingStalls}");
            assert(hSum.GameplayHitches == 2 && hSum.LoadingHitches == 3 && hSum.SampledHitches == 5,
                $"Expected 2 gameplay hitches + 3 load/menu hitches (5 total), got {hSum.GameplayHitches} / {hSum.LoadingHitches} / {hSum.SampledHitches}");
        }
        finally
        {
            try { Directory.Delete(hangTmp, recursive: true); } catch { }
        }

        string inspectorCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LiveInspector.cs"));
        string sessionCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SessionHistoryStore.cs"));
        string mipCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"));
        assert(inspectorCs.Contains("allow_unfiltered", StringComparison.Ordinal) && inspectorCs.Contains("Missing core/inspect 'op'", StringComparison.Ordinal),
            "LiveInspector must guard against missing op and unfiltered GameObject scans");
        assert(sessionCs.Contains("DetectSptVersion", StringComparison.Ordinal) && !sessionCs.Contains("SptVersion = \"4.1.6\"", StringComparison.Ordinal),
            "SessionHistoryStore must detect SPT version dynamically instead of hardcoding 4.1.6");
        assert(mipCs.Contains("dormant_nonstream_mb", StringComparison.Ordinal) && mipCs.Contains("upload_rate_10s_per_sec", StringComparison.Ordinal),
            "MipStreamingDomain must expose dormant_nonstream_mb and rolling upload_rate_10s_per_sec");
    }

    private static void TestSpt5Il2CppPortInvariants(string modRoot, Action<bool, string> assert)
    {
        // 1. Offline GameAssembly.dll+RVA IL2CPP symbolization from methods.tsv (exact, mid-body offset, and COMDAT shared body)
        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_spt5_il2cpp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string tsv = Path.Combine(tmp, "methods.tsv");
            File.WriteAllText(tsv,
                "6C2000\tABossLogic$$OnDrawGizmosSelected\n" +
                "6C2000\tEFT.GameWorld$$OnDestroy\n" +
                "6C2000\tSomeOther$$EmptyStub\n" +
                "1234000\tEFT.Player$$ManualUpdate\n" +
                "1234500\tEFT.Player$$LateUpdate\n",
                Encoding.UTF8);

            var stack = new List<CrashFrameDto>
            {
                new() { Index = 0, Module = "GameAssembly.dll", RvaHex = "0x123401C", IpHex = "0x7FF80123401C" },
                new() { Index = 1, Module = "GameAssembly.dll", RvaHex = "0x6C2000", IpHex = "0x7FF8006C2000" },
                new() { Index = 2, Module = "UnityPlayer.dll", RvaHex = "0x1000", IpHex = "0x7FF900001000" }
            };
            CrashSymbolizer.SymbolizeGameAssemblyFramesFromTsv(stack, tsv);
            assert(stack[0].Symbol == "GameAssembly.dll!EFT.Player$$ManualUpdate+0x1C",
                $"Expected mid-body IL2CPP symbol with +0x1C delta, got '{stack[0].Symbol}'");
            assert(stack[1].Symbol == "GameAssembly.dll!ABossLogic$$OnDrawGizmosSelected (+2 shared)+0x0",
                $"Expected shared-body IL2CPP annotation (+2 shared), got '{stack[1].Symbol}'");
            assert(string.IsNullOrEmpty(stack[2].Symbol),
                "Non-GameAssembly.dll frames must remain untouched for dbghelp.dll");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }

        // 2. SPT 5.0 Client & Preloader architecture invariants
        string pluginCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        assert(pluginCs.Contains(": BasePlugin", StringComparison.Ordinal)
            && pluginCs.Contains("com.sptushonka.core", StringComparison.Ordinal)
            && pluginCs.Contains("public TelemetryHostBehaviour(IntPtr pointer) : base(pointer)", StringComparison.Ordinal)
            && pluginCs.Contains("ConsoleCommandRegistry.RegisterCommandGroup<TelemetryConsoleCommands>()", StringComparison.Ordinal),
            "Plugin.cs must inherit BasePlugin, depend on com.sptushonka.core, define TelemetryHostBehaviour(IntPtr), and register console commands");

        string preloaderCs = File.ReadAllText(Path.Combine(modRoot, "Preloader", "CrashPreloader.cs"), Encoding.UTF8);
        assert(preloaderCs.Contains(": BasePatcher", StringComparison.Ordinal)
            && preloaderCs.Contains("LogLevelFilter", StringComparison.Ordinal),
            "Preloader/CrashPreloader.cs must inherit BepInEx 6 BasePatcher and implement ILogListener.LogLevelFilter");

        string hudCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HudBanner.cs"), Encoding.UTF8);
        assert(hudCs.Contains("public HudBannerHost(IntPtr pointer) : base(pointer)", StringComparison.Ordinal),
            "HudBannerHost must declare MonoBehaviour(IntPtr) constructor for IL2CPP");

        string errCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "ErrorWatchdogDomain.cs"), Encoding.UTF8);
        assert(!errCs.Contains("GCModeChanged +=", StringComparison.Ordinal)
            && errCs.Contains("GarbageCollector.GCMode", StringComparison.Ordinal),
            "ErrorWatchdogDomain must poll GarbageCollector.GCMode instead of hooking stripped add_GCModeChanged");

        string bundlerCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        assert(bundlerCs.Contains("HarvestTushonkaLogs", StringComparison.Ordinal)
            && bundlerCs.Contains("tushonka.log", StringComparison.Ordinal),
            "ReplaySnapshotBundler must harvest SPT 5.0 tushonka.log and tushonka.fault.*.log");

        string harmonyCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "HarmonyAuditDomain.cs"), Encoding.UTF8);
        assert(harmonyCs.Contains("ReadSharedBodyGuards", StringComparison.Ordinal)
            && harmonyCs.Contains("ReadModulePatchMissing", StringComparison.Ordinal)
            && harmonyCs.Contains("InlinedIntoAttribute", StringComparison.Ordinal),
            "HarmonyAuditDomain must audit SharedBodyGuard, ModulePatch.Missing, and [InlinedInto]");
    }

    private static void TestSpt5Phase2Platform(string modRoot, Action<bool, string> assert)
    {
        // 1. UnityExplorerXDX bridge triple-gate security & actions
        string ueCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "UnityExplorerBridgeDomain.cs"), Encoding.UTF8);
        assert(ueCs.Contains("Plugin.EffectiveHttpEnabled", StringComparison.Ordinal)
            && ueCs.Contains("Plugin.EffectiveRemoteControlEnabled", StringComparison.Ordinal)
            && ueCs.Contains("Plugin.EffectiveLiveCSharpEvalEnabled", StringComparison.Ordinal)
            && ueCs.Contains("throw new UnauthorizedAccessException", StringComparison.Ordinal),
            "UnityExplorerBridgeDomain ue/eval must enforce triple-gate (HTTP + Remote + LiveCSharpEval)");
        foreach (string action in new[] { "\"eval\"", "\"inspect\"", "\"hooks\"", "\"ui\"" })
            assert(ueCs.Contains(action, StringComparison.Ordinal), $"UnityExplorerBridgeDomain missing action {action}");

        string srvCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"), Encoding.UTF8);
        assert(srvCs.Contains("catch (UnauthorizedAccessException", StringComparison.Ordinal),
            "LoopbackServer must map UnauthorizedAccessException from triple-gated actions to HTTP 403");

        // 2. Public TelemetryBus extensibility API
        string busCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "TelemetryBus.cs"), Encoding.UTF8);
        foreach (string api in new[] { "public static class TelemetryBus", "RegisterSnapshot", "RegisterAction", "RegisterMutator", "RegisterCaveRange", "EmitEvent", "EmitEtwMarker" })
            assert(busCs.Contains(api, StringComparison.Ordinal), $"TelemetryBus missing public API '{api}'");

        // 3. IL2CPP shared-body & native RVA guards in SurgicalProbeRunner and GpuProbeRunner
        string probeCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SurgicalProbeRunner.cs"), Encoding.UTF8);
        assert(probeCs.Contains("SharedBodyAttribute", StringComparison.Ordinal)
            && probeCs.Contains("seenNativeRvas", StringComparison.Ordinal)
            && probeCs.Contains("InlinedIntoAttribute", StringComparison.Ordinal),
            "SurgicalProbeRunner must skip IL2CPP shared-body methods and deduplicate native RVAs");

        string gpuCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"), Encoding.UTF8);
        assert(gpuCs.Contains("Il2CppSystem.Array", StringComparison.Ordinal)
            && gpuCs.Contains("SharedBodyAttribute", StringComparison.Ordinal),
            "GpuProbeRunner must handle Il2CppSystem.Array and guard against IL2CPP shared-body methods");

        // 4. CliHelp coverage for eval and ue commands (zero em/en dashes)
        foreach (string cmd in new[] { "eval", "ue" })
        {
            string h = CliHelp.GetHelpText(cmd);
            assert(!string.IsNullOrWhiteSpace(h) && h.Contains("USAGE", StringComparison.Ordinal), $"CliHelp missing help for '{cmd}'");
            assert(!h.Contains('\u2014') && !h.Contains('\u2013'), $"CliHelp for '{cmd}' contains em/en dash");
        }
        string actHelp = CliHelp.GetHelpText("actions");
        foreach (string a in new[] { "il2cpp/resolve_rva", "il2cpp/dump_type", "ue/eval", "ue/inspect", "ue/hooks", "ue/ui" })
            assert(actHelp.Contains(a, StringComparison.Ordinal), $"CliHelp actions missing '{a}'");

        // 5. Phase 2.5 platform additions: @ue + IL2CPP collections/unwrapping, il2cpp/dump_type, TelemetryBus F10 export, console commands
        string inspectCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LiveInspector.cs"), Encoding.UTF8);
        assert(inspectCs.Contains("\"@ue\"", StringComparison.Ordinal)
            && inspectCs.Contains("UnwrapIl2CppObject", StringComparison.Ordinal)
            && inspectCs.Contains("TryReadIl2CppCollectionIndex", StringComparison.Ordinal)
            && inspectCs.Contains("Il2CppSystem.Array", StringComparison.Ordinal),
            "LiveInspector must support @ue shorthand, IL2CPP derived-type unwrapping, and IL2CPP collections");

        string il2cppCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "Il2CppDiagDomain.cs"), Encoding.UTF8);
        assert(il2cppCs.Contains("\"dump_type\"", StringComparison.Ordinal)
            && il2cppCs.Contains("il2cpp_field_get_offset", StringComparison.Ordinal)
            && il2cppCs.Contains("ReadClassInjectorStats", StringComparison.Ordinal)
            && il2cppCs.Contains("GetRegisteredCavesSnapshot", StringComparison.Ordinal),
            "Il2CppDiagDomain must expose il2cpp/dump_type, ClassInjector stats, and registered_caves");

        string bundlerCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        assert(bundlerCs.Contains("GetRegisteredExternalSnapshotNames", StringComparison.Ordinal)
            && bundlerCs.Contains("ext_", StringComparison.Ordinal),
            "ReplaySnapshotBundler must export TelemetryBus external snapshots into ext_<name>.json on F10");

        string pluginCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        assert(pluginCs.Contains("\"telem.ue\"", StringComparison.Ordinal)
            && pluginCs.Contains("\"telem.bench\"", StringComparison.Ordinal)
            && pluginCs.Contains("\"telem.dev\"", StringComparison.Ordinal),
            "Plugin.cs must register telem.ue, telem.bench, and non-persisted telem.dev console commands");

        // 5b. Critic-hardening invariants: native backtrace, Il2CppSymbolResolver cache/RVA split, RingRecorder pointer identity + Boehm GC,
        // TelemetryBus BCL unwrapping + built-in guard, UE incomplete-eval reset + hook safety, WPR CoreCLR JIT, and package.ps1
        string hangC = File.ReadAllText(Path.Combine(modRoot, "Native", "OdtHangWatch.c"), Encoding.UTF8);
        assert(hangC.Contains("OdtHang_CaptureBacktrace", StringComparison.Ordinal), "OdtHangWatch.c must export OdtHang_CaptureBacktrace");

        string resolverCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "Il2CppSymbolResolver.cs"), Encoding.UTF8);
        assert(resolverCs.Contains("(long BaseRva, bool IncludeSignature)", StringComparison.Ordinal)
            && resolverCs.Contains("bool allowRawRva", StringComparison.Ordinal)
            && resolverCs.Contains("NativeCave!", StringComparison.Ordinal)
            && resolverCs.Contains("TryCaptureNativeCaller", StringComparison.Ordinal),
            "Il2CppSymbolResolver must key cache by (BaseRva, IncludeSignature), gate raw RVAs, use NativeCave! prefix, and expose TryCaptureNativeCaller");

        string ringCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "RingRecorder.cs"), Encoding.UTF8);
        assert(ringCs.Contains("_camPtrStack", StringComparison.Ordinal)
            && ringCs.Contains("boehmGcHit", StringComparison.Ordinal),
            "RingRecorder must key camera stack by native IntPtr Pointer and track Boehm GC pauses");

        assert(busCs.Contains("UnwrapTokenToBcl", StringComparison.Ordinal)
            && busCs.Contains("RegisterExternalSnapshot", StringComparison.Ordinal)
            && busCs.Contains("Records.Clear()", StringComparison.Ordinal),
            "TelemetryBus must unwrap JSON tokens to BCL, protect built-in keys, and clear Records on Detach");

        assert(ueCs.Contains("incompleteRemainder", StringComparison.Ordinal)
            && ueCs.Contains("HooksScrollPool", StringComparison.Ordinal)
            && ueCs.Contains("TryGetInspectorTargetByIndex", StringComparison.Ordinal),
            "UnityExplorerBridgeDomain must handle incomplete C# eval reset, null HooksScrollPool, and @ue[N] tab lookup");

        string pkgPs1 = File.ReadAllText(Path.Combine(modRoot, "tools", "package.ps1"), Encoding.UTF8);
        assert(pkgPs1.Contains(@"Preloader\bin\Release\net10.0\ODT-Telemetry.Preloader.dll", StringComparison.Ordinal)
            && !pkgPs1.Contains("OdtAllocProf.dll", StringComparison.Ordinal),
            "tools/package.ps1 must stage net10.0 Preloader and omit removed OdtAllocProf.dll");

        string wprp = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        assert(wprp.Contains("Microsoft-Windows-DotNETRuntime", StringComparison.Ordinal)
            && wprp.Contains("Microsoft-Windows-DotNETRuntimeRundown", StringComparison.Ordinal),
            "tools/eft_cpu.wprp must capture CoreCLR .NET 10 JIT/Loader rundown events");

        foreach (string cmd in new[] { "type", "rva" })
        {
            string h = CliHelp.GetHelpText(cmd);
            assert(!string.IsNullOrWhiteSpace(h) && h.Contains("USAGE", StringComparison.Ordinal), $"CliHelp missing help for '{cmd}'");
            assert(!h.Contains('\u2014') && !h.Contains('\u2013'), $"CliHelp for '{cmd}' contains em/en dash");
        }

        // 5c. Behavioral test: key=value action coercion
        string kvJson = OdtTelemetry.Host.Program.BuildJsonFromKeyValuePairs(new[]
        {
            "type=EFT.Player",
            "max_methods=10",
            "include_inherited=true",
            "threshold=0.5",
            "rva=0x6C2000"
        });
        assert(kvJson == "{\"type\":\"EFT.Player\",\"max_methods\":10,\"include_inherited\":true,\"threshold\":0.5,\"rva\":\"0x6C2000\"}",
            $"Unexpected BuildJsonFromKeyValuePairs output: {kvJson}");

        // 5d. Behavioral test: KnownIssuesEngine SPT 5.0 IL2CPP patch-health findings + SummaryMarkdownRenderer
        var ilSum = new BundleSummary();
        ilSum.Memory.ProcessPrivateMb = 3200;
        ilSum.Memory.MonoUsedMb = 400;
        ilSum.Memory.CoreClrHeapMb = 68.5;
        ilSum.Memory.Il2CppPoolLive = 4200;
        ilSum.Memory.ClassInjectorCount = 9;
        ilSum.ModulePatchMissing.Add("BrokenModPatch");
        ilSum.SharedBodyGuardActiveCount = 2;
        ilSum.SharedBodyGuardSkippedCalls = 14;
        ilSum.InlinedPatchedTargetsCount = 3;
        KnownIssuesEngine.EvaluateInto(ilSum, new KnownIssuesCatalog());
        assert(ilSum.Findings.Any(f => f.Id == "IL2CPP_MODULE_PATCH_MISSING")
            && ilSum.Findings.Any(f => f.Id == "IL2CPP_SHARED_BODY_GUARD_SKIPPED")
            && ilSum.Findings.Any(f => f.Id == "IL2CPP_INLINED_PATCH_TARGETS"),
            "KnownIssuesEngine must emit SPT 5.0 ModulePatch.Missing, SharedBodyGuard, and InlinedTargets findings");
        string ilMd = SummaryMarkdownRenderer.Render(ilSum);
        assert(ilMd.Contains("CoreCLR=68.5 MB", StringComparison.Ordinal)
            && ilMd.Contains("Il2CppPool=4200", StringComparison.Ordinal)
            && ilMd.Contains("IL2CPP Runtime / Patch Health", StringComparison.Ordinal),
            $"SummaryMarkdownRenderer missing SPT 5.0 IL2CPP metrics:\n{ilMd}");

        // 6. Behavioral test: BenchRunner UNITY_EXPLORER_UI_OPEN confound + Unity 6 SetPass fallback when Draws == -1
        string tmp25 = Path.Combine(Path.GetTempPath(), "odt_telem_p25_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp25);
        try
        {
            File.WriteAllText(Path.Combine(tmp25, "phases.json"), """
            {
              "unity_explorer_ui_open": true,
              "phases": [
                { "Index": 0, "Name": "Base_0", "IsBaseline": true },
                { "Index": 1, "Name": "Test_A", "IsBaseline": false },
                { "Index": 2, "Name": "Base_1", "IsBaseline": true }
              ]
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(tmp25, "frames.csv"),
                "qpc_ticks,frame,time_s,phase_idx,is_settle,dt_ms,draw_calls,setpass,gpu_clock_mhz\n" +
                "1000,1,0.0,0,0,8.33,-1,420,2580\n" +
                "2000,2,0.1,1,0,8.10,-1,380,2580\n" +
                "3000,3,0.2,2,0,8.33,-1,420,2580\n",
                Encoding.UTF8);

            string md = LiveOrchestrator.AnalyzeBenchCapture(tmp25, asJson: false);
            assert(md.Contains("UNITY_EXPLORER_UI_OPEN", StringComparison.Ordinal)
                && md.Contains("| SetPass |", StringComparison.Ordinal)
                && md.Contains("| 420 |", StringComparison.Ordinal),
                $"AnalyzeBenchCapture Markdown missing UNITY_EXPLORER_UI_OPEN or SetPass fallback:\n{md}");

            string js = LiveOrchestrator.AnalyzeBenchCapture(tmp25, asJson: true);
            assert(js.Contains("\"unity_explorer_ui_confound\": true", StringComparison.Ordinal)
                && js.Contains("\"setpass\":420", StringComparison.Ordinal),
                $"AnalyzeBenchCapture JSON missing unity_explorer_ui_confound or setpass:\n{js}");

            // 7. Behavioral test: SessionHeartbeatRow 19-col SPT 5.0 CSV + 17-col legacy CSV backward compat
            string hb19 = Path.Combine(tmp25, "hb19");
            Directory.CreateDirectory(hb19);
            File.WriteAllText(Path.Combine(hb19, "session_heartbeat.csv"),
                "utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total,coreclr_heap_mb,il2cpp_pool_live\n" +
                "2026-12-22T20:00:00Z,100,10.0,menu,menu,120.0,115.0,2100.5,340.2,1800.0,200.0,12,0,50,0,0,0,72.45,4321\n",
                Encoding.UTF8);
            using (var cap19 = CaptureHandle.Open(hb19))
            {
                var rows19 = cap19.ReadHeartbeat();
                assert(rows19.Count == 1 && Math.Abs(rows19[0].CoreClrHeapMb - 72.45) < 0.01 && rows19[0].Il2CppPoolLive == 4321,
                    $"Expected 19-col heartbeat CoreClrHeapMb=72.45 & Il2CppPoolLive=4321, got {rows19.Count} rows");
            }

            string hb17 = Path.Combine(tmp25, "hb17");
            Directory.CreateDirectory(hb17);
            File.WriteAllText(Path.Combine(hb17, "session_heartbeat.csv"),
                "utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total\n" +
                "2026-12-22T20:00:00Z,100,10.0,menu,menu,120.0,115.0,2100.5,340.2,1800.0,200.0,12,0,50,0,0,0\n",
                Encoding.UTF8);
            using (var cap17 = CaptureHandle.Open(hb17))
            {
                var rows17 = cap17.ReadHeartbeat();
                assert(rows17.Count == 1 && rows17[0].CoreClrHeapMb < 0 && rows17[0].Il2CppPoolLive == -1,
                    "Legacy 17-col heartbeat must default CoreClrHeapMb and Il2CppPoolLive to -1");
            }

            // 8. Behavioral test: Offline MethodAddressToToken.db + MetadataReader symbolization & tushonka.log matching
            string dbDir = Path.Combine(tmp25, "interop_sim");
            Directory.CreateDirectory(dbDir);
            string sharedDllSrc = typeof(BundleSummary).Assembly.Location;
            string sharedAsmName = typeof(BundleSummary).Assembly.GetName().Name!;
            File.Copy(sharedDllSrc, Path.Combine(dbDir, sharedAsmName + ".dll"), overwrite: true);
            var sampleMethod = typeof(KnownIssuesEngine).GetMethod(nameof(KnownIssuesEngine.EvaluateInto))!;
            int sampleToken = sampleMethod.MetadataToken;
            string fakeDb = Path.Combine(dbDir, "MethodAddressToToken.db");
            using (var fs = new FileStream(fakeDb, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(0x4D544D55); // Magic UMTM
                bw.Write(1);          // Version
                bw.Write(1);          // NumAssemblies
                bw.Write(2);          // NumMethods (2 shared entries at same RVA!)
                bw.Write(0);          // placeholder DataOffset
                bw.Write($"{sharedAsmName}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
                int dataOffset = (int)fs.Position;
                bw.Write(0x25F000L);
                bw.Write(0x25F000L);
                bw.Write(sampleToken); bw.Write(0);
                bw.Write(sampleToken); bw.Write(0);
                fs.Seek(16, SeekOrigin.Begin);
                bw.Write(dataOffset);
            }
            bool okDb = CrashSymbolizer.TryResolveFromMethodTokenDb(fakeDb, 0x25F018UL, out string dbSym, out string dbAsm);
            assert(okDb && dbAsm == sharedAsmName
                && dbSym.Contains("KnownIssuesEngine.EvaluateInto", StringComparison.Ordinal)
                && dbSym.Contains("(+1 shared)+0x18", StringComparison.Ordinal),
                $"Expected offline MethodAddressToToken.db resolution with (+1 shared)+0x18, got ok={okDb}, sym='{dbSym}', asm='{dbAsm}'");

            string tushLogDir = Path.Combine(tmp25, "tush_cap");
            Directory.CreateDirectory(Path.Combine(tushLogDir, "logs"));
            File.WriteAllText(Path.Combine(tushLogDir, "logs", "tushonka.log"), "[info] boot ok\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tushLogDir, "logs", "tushonka.fault.1234.log"), "[fault] crash\n", Encoding.UTF8);
            using (var tCap = CaptureHandle.Open(tushLogDir))
            {
                var matched = LogAndTimelineQuery.ResolveLogFiles(tCap, "tushonka");
                assert(matched.Count == 2, $"Expected tushonka selector to match 2 loader logs, got {matched.Count}");
            }
        }
        finally
        {
            try { Directory.Delete(tmp25, recursive: true); } catch { }
        }
    }

    private static void TestSpt5Phase3Domains(string modRoot, Action<bool, string> assert)
    {
        // Obsolete 4.1 files must remain deleted
        assert(!File.Exists(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs")), "Obsolete RenderShadowsDomain.cs must be deleted.");
        assert(!File.Exists(Path.Combine(modRoot, "Client", "Core", "JitResolver.cs")), "Obsolete JitResolver.cs must be deleted.");
        assert(!File.Exists(Path.Combine(modRoot, "Client", "Core", "ReflectionBridge.cs")), "Obsolete ReflectionBridge.cs must be deleted.");

        // Plugin.cs must register all 14 SPT 5.0 domains and clear remote overrides
        string pluginCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        foreach (string dom in new[]
        {
            "new CoreDomain()", "new MemoryDiagDomain()", "new HarmonyAuditDomain()", "new ErrorWatchdogDomain()",
            "new Il2CppDiagDomain()", "new UnityExplorerBridgeDomain()", "new RaidControlDomain()", "new MenuAutomationDomain()",
            "new RenderStackDomain()", "new MipStreamingDomain()", "new CullingDiagDomain()", "new BotsDomain()",
            "new LeakWatchdogDomain()", "new UiDiagDomain()", "ClearFreezeCam()", "ClearRemoteOverrides()"
        })
            assert(pluginCs.Contains(dom, StringComparison.Ordinal), $"Plugin.cs missing Phase 3 wiring '{dom}'.");

        // RenderStackDomain must inspect RenderStack (PbrSky, DistantShadows, RenderStackVolumeSystem) with zero PostProcessing/Smoothie
        string rsCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderStackDomain.cs"), Encoding.UTF8);
        foreach (string tok in new[] { "RenderStackStructure.Core", "PbrSky", "DistantShadows", "stack.VolumeSystem", "HiZGpuCulling", "EmptyWeatherDebugController", "UpdateDateTime" })
            assert(rsCs.Contains(tok, StringComparison.Ordinal), $"RenderStackDomain.cs missing '{tok}'.");
        assert(!rsCs.Contains("PostProcessLayer", StringComparison.Ordinal) && !rsCs.Contains("ReflectionBridge", StringComparison.Ordinal),
            "RenderStackDomain.cs must not reference removed EFT 4.1 PostProcessLayer or ReflectionBridge.");

        // RaidControlDomain & MenuAutomationDomain IL2CPP contracts
        string raidCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RaidControlDomain.cs"), Encoding.UTF8);
        assert(raidCs.Contains("InputManagerUpdateBlockPatch : ModulePatch", StringComparison.Ordinal)
            && raidCs.Contains("TryCast<BaseLocalGame<EftGamePlayerOwner>>()", StringComparison.Ordinal)
            && !raidCs.Contains("new Harmony(", StringComparison.Ordinal),
            "RaidControlDomain.cs must use ModulePatch + TryCast and zero direct Harmony patching.");

        string menuCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MenuAutomationDomain.cs"), Encoding.UTF8);
        assert(menuCs.Contains("AsManaged()", StringComparison.Ordinal) && menuCs.Contains("HealthController", StringComparison.Ordinal),
            "MenuAutomationDomain.cs must bridge IL2CPP Task via AsManaged() and use MainMenuShowOperation.HealthController.");

        // CullingDiagDomain HiZGpuCulling + BotsDomain _internalStorage
        string cullCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CullingDiagDomain.cs"), Encoding.UTF8);
        assert(cullCs.Contains("InspectHiZGpuCulling", StringComparison.Ordinal) && !cullCs.Contains("Chainloader.PluginInfos", StringComparison.Ordinal),
            "CullingDiagDomain.cs must inspect HiZGpuCulling and have zero 4.1 Chainloader.PluginInfos coupling.");

        string botsCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "BotsDomain.cs"), Encoding.UTF8);
        assert(botsCs.Contains("_internalStorage", StringComparison.Ordinal)
            && botsCs.Contains("_allPlayersEverExistedByProfileId", StringComparison.Ordinal)
            && !botsCs.Contains("new Harmony(", StringComparison.Ordinal),
            "BotsDomain.cs must use EFT 1.3.5.1 BotsList._internalStorage, _allPlayersEverExistedByProfileId, and ModulePatch.");

        // UiDiagDomain must be passive with zero Harmony hooks or GetField on Unity types
        string uiCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "UiDiagDomain.cs"), Encoding.UTF8);
        assert(uiCs.Contains("passive_mode = true", StringComparison.Ordinal)
            && !uiCs.Contains("HarmonyLib", StringComparison.Ordinal)
            && !uiCs.Contains("GetField(", StringComparison.Ordinal),
            "UiDiagDomain.cs must be passive with zero HarmonyLib hooks and zero GetField on IL2CPP Unity types.");

        // Live-discovered Phase 3 hardening invariants:
        // 1) Host/Program.cs non-blocking PeekNamedPipe stdin check so open idle harness pipes never hang CLI commands
        string progCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Program.cs"), Encoding.UTF8);
        assert(progCs.Contains("HasReadyRedirectedStdin", StringComparison.Ordinal)
            && progCs.Contains("PeekNamedPipe", StringComparison.Ordinal),
            "Host/Program.cs must check PeekNamedPipe before reading redirected stdin.");

        // 2) Zero TryCast<Il2CppObjectBase>() anywhere under Client/ (Il2CppObjectBase has no native Il2CppClassPtr)
        foreach (string csFile in Directory.EnumerateFiles(Path.Combine(modRoot, "Client"), "*.cs", SearchOption.AllDirectories))
        {
            string src = File.ReadAllText(csFile, Encoding.UTF8);
            assert(!src.Contains("TryCast<Il2CppObjectBase>()", StringComparison.Ordinal),
                $"Client file {Path.GetFileName(csFile)} must not call TryCast<Il2CppObjectBase>() (use 'as Il2CppObjectBase').");
        }

        // 3) MenuAutomationDomain registers menu/select_character for EFT 1.3.5.1 CharacterSelection screen
        assert(menuCs.Contains("\"select_character\"", StringComparison.Ordinal)
            && CliHelp.GetHelpText("actions").Contains("menu/select_character", StringComparison.Ordinal),
            "MenuAutomationDomain and CliHelp must expose menu/select_character.");

        // 4) MipStreamingDomain uses Material.GetTexturePropertyNameIDs(Il2CppSystem.Collections.Generic.List<int>)
        //    (avoids parameterless BlittableArrayWrapper.Unmarshal<int>() MemberAccessException and stripped Shader.GetPropertyType)
        string mipCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        assert(!mipCs.Contains("mat.GetTexturePropertyNameIDs()", StringComparison.Ordinal)
            && mipCs.Contains("new Il2CppSystem.Collections.Generic.List<int>()", StringComparison.Ordinal)
            && mipCs.Contains("mat.GetTexturePropertyNameIDs(propIds)", StringComparison.Ordinal),
            "MipStreamingDomain must use mat.GetTexturePropertyNameIDs(Il2CppSystem.Collections.Generic.List<int>) instead of parameterless BlittableArrayWrapper overload.");

        // 5) LeakWatchdogDomain checks live Il2CppObjectPool delta after Gen2 GC before flagging growth
        string leakCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        assert(leakCs.Contains("PoolLiveCachedCount", StringComparison.Ordinal)
            && leakCs.Contains("il2cpp_pool_live_delta_from_baseline", StringComparison.Ordinal)
            && leakCs.Contains("GC.Collect(2, GCCollectionMode.Forced", StringComparison.Ordinal),
            "LeakWatchdogDomain must measure PoolLiveCachedCount delta post-GC before flagging IL2CPP_OBJECT_POOL_GROWTH.");

        // 6) Code-review P0/P1 hardening invariants:
        //    - BotsDomain uses Il2CppStructArray<Plane> (not managed Plane[]) for GeometryUtility frustum planes
        //    - HudBanner lazily allocates GUIContent on main thread (not static field initializer)
        //    - Plugin.DevSessionOverride never mutates ConfigEntry.Value on telem.dev on
        //    - ModOwnership checks IsFrameworkAssembly/IsRuntimeAssembly before IsGameAssembly (Il2CppInterop/Il2CppSystem)
        //    - SessionHistoryStore contains zero legacy 4.1 com.SPT.* GUIDs
        //    - Native/OdtAllocProf.{c,dll} and broken 4.1 presets are removed
        assert(botsCs.Contains("Il2CppStructArray<Plane> _frustumPlanes", StringComparison.Ordinal)
            && !botsCs.Contains("new Plane[6]", StringComparison.Ordinal),
            "BotsDomain must store _frustumPlanes as Il2CppStructArray<Plane> to avoid implicit discard conversion.");

        string hudCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HudBanner.cs"), Encoding.UTF8);
        assert(!hudCs.Contains("CachedContent = new()", StringComparison.Ordinal)
            && hudCs.Contains("_cachedContent ??= new GUIContent()", StringComparison.Ordinal),
            "HudBanner must lazily allocate GUIContent on Unity main thread inside DrawIfActive.");

        assert(pluginCs.Contains("internal static volatile bool DevSessionOverride", StringComparison.Ordinal)
            && pluginCs.Contains("EffectiveLiveCSharpEvalEnabled", StringComparison.Ordinal),
            "Plugin.cs must isolate telem.dev in-memory override via DevSessionOverride without mutating ConfigEntry.Value.");

        string ownCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ModOwnership.cs"), Encoding.UTF8);
        assert(ownCs.IndexOf("IsFrameworkAssembly(clean)", StringComparison.Ordinal) < ownCs.IndexOf("IsGameAssembly(clean)", StringComparison.Ordinal)
            && ownCs.Contains("Il2Cppmscorlib", StringComparison.Ordinal),
            "ModOwnership must classify Framework/Runtime (Il2CppInterop/Il2Cppmscorlib/Il2CppSystem) before Game.");

        string histCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SessionHistoryStore.cs"), Encoding.UTF8);
        assert(!histCs.Contains("com.SPT.", StringComparison.Ordinal),
            "SessionHistoryStore must not contain legacy 4.1 com.SPT.* GUID literals.");

        assert(!File.Exists(Path.Combine(modRoot, "Native", "OdtAllocProf.dll"))
            && !File.Exists(Path.Combine(modRoot, "Native", "OdtAllocProf.c"))
            && !File.Exists(Path.Combine(modRoot, "Client", "presets", "enginefixes_ab.json")),
            "Dead 4.1 OdtAllocProf binaries/sources and broken 4.1 presets must remain deleted.");

        string wprp = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        assert(wprp.Contains("Value=\"0x19\"", StringComparison.Ordinal)
            && wprp.Contains("Value=\"0x58\"", StringComparison.Ordinal)
            && wprp.Contains("Value=\"0x98\"", StringComparison.Ordinal),
            "tools/eft_cpu.wprp must include CoreCLR LoaderKeyword (0x8) and EndEnumeration (0x80) rundown keywords.");
    }

    private static void TestV300Alpha1PreReleaseRegressions(string modRoot, Action<bool, string> assert)
    {
        // 1. CLI flag parsing: --assembly / --namespace / --search must NOT leak values as positional args
        var pos1 = OdtTelemetry.Host.Program.GetAllPositionals(new[] { "--list", "--assembly", "Assembly-CSharp", "--namespace", "EFT", "--limit", "50" });
        assert(pos1.Count == 0, $"Expected 0 positionals when passing --assembly/--namespace, got [{string.Join(", ", pos1)}]");
        var pos2 = OdtTelemetry.Host.Program.GetAllPositionals(new[] { "-s", "HealthController", "-a", "Assembly-CSharp", "-n", "EFT.HealthSystem" });
        assert(pos2.Count == 0, $"Expected 0 positionals for -s/-a/-n flags, got [{string.Join(", ", pos2)}]");

        // 2. Unity 6 Release DrawCalls == -1 -> DrawCallsMean is null, SetPassMean & SetPass-matched covariate diff work
        var u6A = new List<FrameRow>();
        var u6B = new List<FrameRow>();
        for (int i = 0; i < 40; i++)
        {
            u6A.Add(new FrameRow { Frame = i + 1, TimeS = i * 0.016, DtMs = 12.0, DrawCalls = -1, Setpass = 720, CamCount = 1, BotsAlive = 30, BotsVisible = 14 });
            u6B.Add(new FrameRow { Frame = i + 1, TimeS = i * 0.016, DtMs = 9.5, DrawCalls = -1, Setpass = 710, CamCount = 1, BotsAlive = 30, BotsVisible = 14 });
        }
        var sumA = SignalAnalyzer.SummarizeFrames(u6A);
        assert(sumA.DrawCallsMean == null, $"Unity 6 DrawCalls=-1 must produce DrawCallsMean=null, got {sumA.DrawCallsMean}");
        assert(sumA.SetpassMean.HasValue && Math.Abs(sumA.SetpassMean.Value - 720.0) < 0.1, $"Expected SetpassMean=720, got {sumA.SetpassMean}");
        assert(sumA.BotsVisibleMean.HasValue && Math.Abs(sumA.BotsVisibleMean.Value - 14.0) < 0.1, $"Expected BotsVisibleMean=14, got {sumA.BotsVisibleMean}");

        var cov = SignalAnalyzer.CompareCovariateMatched(u6A, u6B, minBucketFrames: 30);
        assert(cov.Count == 1 && cov[0].BucketLabel == "SetPass 600-900" && Math.Abs(cov[0].DeltaP50Ms - (-2.5)) < 0.01,
            $"Expected 1 SetPass 600-900 covariate bucket with -2.5ms delta, got count={cov.Count}");

        // 3. DiffEngine Unity 6 SetPass + p99 + Bots Visible + CaptureStore BepInXDX raw log + EngineFixes 5.0 snapshot + IL2CPP Player-prev
        string tmp = Path.Combine(Path.GetTempPath(), "odt_telem_v3a1_" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(tmp, "u6A");
        string dirB = Path.Combine(tmp, "u6B");
        Directory.CreateDirectory(Path.Combine(dirA, "snapshots"));
        Directory.CreateDirectory(Path.Combine(dirA, "logs"));
        Directory.CreateDirectory(Path.Combine(dirB, "snapshots"));
        try
        {
            var csvA = new StringBuilder("qpc_ticks,frame,time_s,is_settle,dt_ms,draw_calls,setpass,cam_count,bots_alive,bots_visible\n");
            var csvB = new StringBuilder("qpc_ticks,frame,time_s,is_settle,dt_ms,draw_calls,setpass,cam_count,bots_alive,bots_visible\n");
            for (int i = 0; i < 35; i++)
            {
                csvA.AppendLine($"{1000 + i},{i + 1},{(i * 0.016):F3},0,12.0,-1,720,1,30,14");
                csvB.AppendLine($"{1000 + i},{i + 1},{(i * 0.016):F3},0,9.5,-1,710,1,30,14");
            }
            File.WriteAllText(Path.Combine(dirA, "frames.csv"), csvA.ToString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirB, "frames.csv"), csvB.ToString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirA, "logs", "LogOutput.log"),
                "[Info   :  BepInXDX] Loading [ODT-Telemetry 3.0.0]\n[Info   :  BepInXDX] Loading [ODT-EngineFixes 1.0.0]\n",
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirA, "logs", "Player-prev.log"),
                "0x00007FF800001234 (GameAssembly) il2cpp_runtime_invoke\n",
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirA, "snapshots", "enginefixes.json"), """
            {
              "version": "1.0.0-alpha.1+abc1234",
              "master_enabled": true,
              "systems": { "total": 6, "active": 6, "faulted": 0 },
              "native": { "counts": { "total": 38, "active": 38, "caves": 21, "failed": 0 } }
            }
            """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dirB, "snapshots", "enginefixes.json"), """
            {
              "version": "1.0.0-alpha.1+abc1234",
              "master_enabled": false,
              "systems": { "total": 6, "active": 0, "faulted": 0 },
              "native": { "counts": { "total": 38, "active": 0, "caves": 0, "failed": 0 } }
            }
            """, Encoding.UTF8);

            using var capA = CaptureHandle.Open(dirA);
            using var capB = CaptureHandle.Open(dirB);
            var sumCapA = capA.BuildSummary();
            var sumCapB = capB.BuildSummary();

            assert(sumCapA.Mods.Count == 2 && sumCapA.Mods.Any(m => m.Name == "ODT-Telemetry"),
                $"Raw BepInXDX LogOutput.log parser should find 2 mods, got {sumCapA.Mods.Count}");
            assert(sumCapA.Findings.Any(f => f.Id == "PREVIOUS_SESSION_CRASHED"),
                "Player-prev.log containing il2cpp_ marker must raise PREVIOUS_SESSION_CRASHED");
            assert(sumCapA.System.EngineFixesBanner.Contains("native=38/38", StringComparison.Ordinal) && !sumCapA.System.EngineFixesDisabledAll,
                $"Expected EngineFixes 5.0 active banner, got '{sumCapA.System.EngineFixesBanner}'");
            assert(sumCapB.System.EngineFixesDisabledAll && sumCapB.Findings.Any(f => f.Id == "ENGINEFIXES_DISABLED_ALL"),
                "EngineFixes 5.0 master_enabled=false must set EngineFixesDisabledAll and raise ENGINEFIXES_DISABLED_ALL");

            string diffMd = DiffEngine.RenderMarkdownDiff(capA, capB, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "perf" });
            assert(diffMd.Contains("dt p99 (ms)", StringComparison.Ordinal)
                && diffMd.Contains("SetPass (mean)", StringComparison.Ordinal)
                && diffMd.Contains("Bots Visible (mean)", StringComparison.Ordinal)
                && diffMd.Contains("SetPass-Matched Comparison", StringComparison.Ordinal)
                && !diffMd.Contains("Draw Calls (mean)", StringComparison.Ordinal),
                $"DiffEngine Unity 6 output unexpected:\n{diffMd}");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }

        // 4. Static invariants for P0/P1 pre-release fixes (updated for H5: retain cave_allocs + active=2 until drained)
        string nprobeC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_nprobe.c"), Encoding.UTF8);
        assert(nprobeC.Contains("g_nprobe.cave_alloc_count > 0u", StringComparison.Ordinal)
            && nprobeC.Contains("InterlockedExchange(&g_nprobe.active, 2)", StringComparison.Ordinal),
            "hangwatch_nprobe.c must retain cave_allocs and sticky active=2 when caves_clear == 0 or !all_idle");

        string targets = File.ReadAllText(Path.Combine(modRoot, "build", "Spt.Common.targets"), Encoding.UTF8);
        assert(targets.Contains("'$(SptDeploy)' == 'true' and '$(Configuration)' == 'Debug'", StringComparison.Ordinal),
            "Spt.Common.targets SptValidateMod must guard SptDeploy check with Configuration == Debug");

        string probeCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SurgicalProbeRunner.cs"), Encoding.UTF8);
        assert(probeCs.Contains("inlAttr.DirectCalls == 0", StringComparison.Ordinal)
            && probeCs.Contains("\"Il2CppInterop.\"", StringComparison.Ordinal),
            "SurgicalProbeRunner must skip fully inlined methods (DirectCalls == 0) and Il2CppInterop. frames in FindCaller");

        string bundlerSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        assert(bundlerSrc.Contains("tushonka.fault.{Environment.ProcessId}.log", StringComparison.Ordinal),
            "ReplaySnapshotBundler.HarvestTushonkaLogs must skip the running process's exclusively locked fault log");

        string memCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MemoryDiagDomain.cs"), Encoding.UTF8);
        assert(memCs.Contains("_gfxDriverMemUnsupported", StringComparison.Ordinal),
            "MemoryDiagDomain must latch GetAllocatedMemoryForGraphicsDriver failures");

        string bridgeCs = File.ReadAllText(Path.Combine(modRoot, "examples", "TelemetryBusBridge.cs"), Encoding.UTF8);
        assert(bridgeCs.Contains("_lastAssemblyCount", StringComparison.Ordinal) && !bridgeCs.Contains("if (_resolved) return _busType != null;\r\n        _resolved = true;", StringComparison.Ordinal),
            "examples/TelemetryBusBridge.cs must not permanently latch _resolved=true before ODT-Telemetry loads");
    }
}
