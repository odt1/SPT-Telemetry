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
        run("Host v2: CliHelp covers every command, all 15 domains, all 19 actions, mutators, and env", () => TestCliHelpCoverage(assert));
        run("Host v2: Core-review regression invariants across Client, Native, Preloader, and Packaging", () => TestCoreReviewInvariants(modRoot, assert));
        run("Host v2: v2.0.1 live-capture regressions (WPR profile, gpuprobe 160/idempotency/callers, CaptureStore Private MB/status, ledger, leaks)", () => TestLiveCaptureRegressions(modRoot, assert));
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
            "sql", "crash", "status", "caps", "action", "inspect", "flush", "probe", "gpuprobe",
            "alloc", "bench", "capture", "smoke", "watch", "harvest"
        };
        foreach (string c in cmds)
        {
            string h = CliHelp.GetHelpText(c);
            assert(!string.IsNullOrWhiteSpace(h) && h.Contains("USAGE", StringComparison.Ordinal),
                $"Missing or malformed CLI help text for command '{c}'");
            assert(!h.Contains('\u2014') && !h.Contains('\u2013'), $"CLI help for '{c}' contains em/en dash");
        }

        string domHelp = CliHelp.GetHelpText("domains");
        string[] all15Domains =
        {
            "mods", "configs", "player_state", "shadows", "scene", "mipstreaming", "culling",
            "memory", "bots", "harmony", "leaks", "errors", "hangs", "session_raids", "ui"
        };
        foreach (string d in all15Domains)
            assert(domHelp.Contains(d, StringComparison.Ordinal), $"CliHelp 'domains' missing domain '{d}'");

        string actHelp = CliHelp.GetHelpText("actions");
        string[] all19Actions =
        {
            "core/set_config", "core/inspect", "core/screenshot", "core/modprofiler",
            "weather/set", "weather/lock", "raid/pose", "raid/freeze_cam", "raid/ads",
            "menu/state", "menu/start_raid", "menu/leave_raid",
            "bots/pause_ai", "bots/clear", "bots/spawn",
            "watchdogs/clear_errors", "ui/capture", "debug/hang", "debug/burst"
        };
        foreach (string a in all19Actions)
            assert(actHelp.Contains(a, StringComparison.Ordinal), $"CliHelp 'actions' missing action '{a}'");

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
        // 1. LiveOrchestrator WPR profile name must match tools/eft_cpu.wprp Profile Name
        string wprp = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        string orchCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Orchestration", "LiveOrchestrator.cs"), Encoding.UTF8);
        assert(wprp.Contains("Name=\"ODT_EFT_CPU\"", StringComparison.Ordinal), "eft_cpu.wprp must declare Profile Name=\"ODT_EFT_CPU\"");
        assert(orchCs.Contains("!ODT_EFT_CPU\\\"", StringComparison.Ordinal) && !orchCs.Contains("!EftCpuProfile", StringComparison.Ordinal),
            "LiveOrchestrator must invoke WPR with !ODT_EFT_CPU matching eft_cpu.wprp");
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

        // 4. LeakWatchdogDomain skips sealed pure-string/primitive graphs while preserving UnityEngine.Object / unsealed ref types
        string leakCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        assert(leakCs.Contains("t.IsSealed", StringComparison.Ordinal) && leakCs.Contains("BindingFlags.DeclaredOnly", StringComparison.Ordinal),
            "LeakWatchdogDomain.CanContainManagedRefCore must walk declared+inherited fields of sealed non-Unity classes");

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
}
