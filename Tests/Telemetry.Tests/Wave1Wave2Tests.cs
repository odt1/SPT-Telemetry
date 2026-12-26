using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OdtTelemetry.Core;
using OdtTelemetry.Host.Orchestration;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Tests;

internal static class Wave1Wave2Tests
{
    public static void RunAll(string modRoot, Action<string, Action> run, Action<bool, string> assert)
    {
        run("Wave 1+2: BundleSummary <-> REPORT.html JSON key parity (coreclr_heap_mb, il2cpp_pool_live, present_mon, hitches)", () => TestReportHtmlJsonKeyParity(modRoot, assert));
        run("Wave 1+2: TelemetryJson BOM strip, AllowReadingFromString, TryGetNode null, case-collision, IntPtr/Type converters", () => TestTelemetryJsonEdgeCases(assert));
        run("Wave 1+2: PrivacyScrubber JSON escaped-quote safety, FIKA IPs/IPv6/peer logs, quoted passwords, ReDoS bounds", () => TestPrivacyScrubberWave1(assert));
        run("Wave 1+2: KnownIssuesEngine real F10 config ordering, EF 5.0 rule cap, FIKA Headless blacklist", () => TestKnownIssuesWave1(assert));
        run("Wave 1+2: CaptureStore install_hygiene Critical, session_delta, Player-prev tight regex, ListFiles traversal guard", () => TestCaptureStoreWave1Wave2(assert));
        run("Wave 1+2: LiveOrchestrator watch Host/port/[::1]/chunked hardening & CLI '--' sentinel", () => TestHostWatchAndCli(assert));
        run("Wave 1+2: Client/Preloader/Native hardening invariants (stale Newtonsoft guard, triple-gate, FIKA, lockless .pdata, nprobe)", () => TestClientNativeInvariants(modRoot, assert));
        run("3.0.2 Code Review: SessionDelta round-trip, PrivacyScrubber JSON/FIKA/keys, CLI --port, Watch media-type, Shadow-DLL IDs, Native/Client invariants", () => TestCodeReview302Regressions(modRoot, assert));
    }

    private static void TestReportHtmlJsonKeyParity(string modRoot, Action<bool, string> assert)
    {
        var summary = new BundleSummary
        {
            SchemaVersion = 2,
            SourceKind = "replay",
            GameplayHitches = 3,
            LoadingHitches = 2,
            LoadingStalls = 1,
            PresentMon = new PresentMonSummaryDto
            {
                Frames = 120,
                FpsP50 = 98.4,
                CpuBusyP50Ms = 7.2,
                GpuBusyP50Ms = 8.9,
                BottleneckHint = "GPU-bound"
            },
            Memory = new MemorySummaryDto
            {
                CoreClrHeapMb = 64.5,
                Il2CppPoolLive = 1234,
                Il2CppPoolDisplaced = 7,
                ClassInjectorCount = 42
            },
            SessionHeartbeat = new List<SessionHeartbeatRow>
            {
                new() { Utc = "2026-12-25T00:00:00Z", UptimeS = 10, CoreClrHeapMb = 64.5, Il2CppPoolLive = 1234 },
                new() { Utc = "2026-12-25T00:00:10Z", UptimeS = 20, CoreClrHeapMb = 66.0, Il2CppPoolLive = 1250 }
            }
        };

        string json = JsonSerializer.Serialize(summary, TelemetryJsonContext.Default.BundleSummary);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var mem = root.GetProperty("memory");
        assert(mem.TryGetProperty("coreclr_heap_mb", out var clrEl) && Math.Abs(clrEl.GetDouble() - 64.5) < 0.01,
            "MemorySummaryDto must serialize as 'coreclr_heap_mb' (not 'core_clr_heap_mb')");
        assert(mem.TryGetProperty("il2cpp_pool_live", out var plEl) && plEl.GetInt32() == 1234,
            "MemorySummaryDto must serialize as 'il2cpp_pool_live' (not 'il2_cpp_pool_live')");
        assert(mem.TryGetProperty("il2cpp_pool_displaced", out var pdEl) && pdEl.GetInt32() == 7,
            "MemorySummaryDto must serialize as 'il2cpp_pool_displaced'");
        assert(!mem.TryGetProperty("core_clr_heap_mb", out _), "Must not emit split core_clr_heap_mb");
        assert(!mem.TryGetProperty("il2_cpp_pool_live", out _), "Must not emit split il2_cpp_pool_live");

        var hb0 = root.GetProperty("session_heartbeat")[0];
        assert(hb0.TryGetProperty("coreclr_heap_mb", out _), "SessionHeartbeatRow must serialize 'coreclr_heap_mb'");
        assert(hb0.TryGetProperty("il2cpp_pool_live", out _), "SessionHeartbeatRow must serialize 'il2cpp_pool_live'");

        string html = ReportHtmlRenderer.RenderFromJson(json);
        assert(html.Contains("D.present_mon", StringComparison.Ordinal), "REPORT.html must render D.present_mon");
        assert(html.Contains("loading_hitches", StringComparison.Ordinal), "REPORT.html must display split loading_hitches");
        assert(html.Contains("Master Enabled = OFF", StringComparison.Ordinal), "REPORT.html banner must use SPT 5.0 EngineFixes wording");
        assert(html.Contains("drawCharts()", StringComparison.Ordinal), "REPORT.html resize must redraw canvases without wiping #content");
    }

    private sealed class NumberFromStringDto
    {
        public int Count { get; set; }
        public float Scale { get; set; }
    }

    private static void TestTelemetryJsonEdgeCases(Action<bool, string> assert)
    {
        // BOM stripping
        string bomJson = "\uFEFF{\"value\":null,\"num\":\"42\"}";
        var obj = TelemetryJson.ParseObject(bomJson);
        assert(obj.TryGetNode("value", out var nullVal) && nullVal == null, "TryGetNode must distinguish explicit null from missing key");
        assert(!obj.TryGetNode("missing", out _), "TryGetNode must return false for absent key");
        assert(TelemetryJson.TryParseObject(bomJson, out var obj2) && obj2 != null, "TryParseObject must handle UTF-8 BOM");

        // AllowReadingFromString
        var dto = TelemetryJson.Deserialize<NumberFromStringDto>("\uFEFF{\"Count\":\"123\",\"Scale\":\"1.5\"}");
        assert(dto != null && dto.Count == 123 && Math.Abs(dto.Scale - 1.5f) < 0.001f, "Deserialize must accept quoted numbers");

        // Case-colliding keys fail eagerly
        assert(!TelemetryJson.TryParseObject("{\"Id\":1,\"id\":2}", out _), "Case-colliding keys must fail TryParseObject eagerly");

        // IntPtr / UIntPtr / Type / MemberInfo fallback converters (external TelemetryBus safety)
        string extJson = TelemetryJson.Serialize(new
        {
            ptr = new IntPtr(0x1234ABCD),
            uptr = new UIntPtr(0xCAFEBABEu),
            t = typeof(BundleSummary),
            m = typeof(BundleSummary).GetProperty(nameof(BundleSummary.SourceKind))
        });
        using var extDoc = JsonDocument.Parse(extJson);
        assert(extDoc.RootElement.GetProperty("ptr").GetString() == "0x1234ABCD", "IntPtr converter must format hex");
        assert(extDoc.RootElement.GetProperty("t").GetString()!.Contains("BundleSummary", StringComparison.Ordinal), "Type converter must serialize full name");
    }

    private static void TestPrivacyScrubberWave1(Action<bool, string> assert)
    {
        var ctx = new ScrubContext
        {
            UserProfileDir = @"C:\Users\Alice",
            GameRootDir = @"D:\Games\SPT5",
            ProfileId = "6b2aad57d2767585fc94978b",
            ProfileNickname = "AlicePMC",
            MachineName = "ALICE-RIG-01"
        };

        // Valid JSON with escaped quotes inside command line & quoted password with spaces/symbols
        string inputJson = "{\"cmd\":\"EscapeFromTarkov.exe -token=\\\"superSecretToken999\\\"\",\"note\":\"Password=\\\"my p@ss word!\\\"\",\"keep\":\"127.0.0.1:6969\"}";
        string scrubbedJson = PrivacyScrubber.ScrubText(inputJson, ctx, isJson: true);
        using (var parsed = JsonDocument.Parse(scrubbedJson))
        {
            string cmd = parsed.RootElement.GetProperty("cmd").GetString() ?? string.Empty;
            string note = parsed.RootElement.GetProperty("note").GetString() ?? string.Empty;
            string keep = parsed.RootElement.GetProperty("keep").GetString() ?? string.Empty;
            assert(!cmd.Contains("superSecretToken999", StringComparison.Ordinal), $"Token leaked in JSON: {cmd}");
            assert(!note.Contains("my p@ss word!", StringComparison.Ordinal), $"Quoted password with spaces leaked: {note}");
            assert(keep == "127.0.0.1:6969", $"Loopback should be preserved: {keep}");
        }

        // FIKA config keys & logs (Force IP, Force Bind IP, Cached local IPs, IPv6, peer logs)
        assert(PrivacyScrubber.IsSensitiveConfigKey("Network", "Force IP"), "Force IP must be sensitive");
        assert(PrivacyScrubber.IsSensitiveConfigKey("Network", "Force Bind IP"), "Force Bind IP must be sensitive");
        assert(PrivacyScrubber.ScrubConfigValue("Network", "Force IP", "203.0.113.55") == "<REDACTED>", "Non-loopback Force IP must redact");
        assert(PrivacyScrubber.ScrubConfigValue("Network", "Force IP", "127.0.0.1") == "127.0.0.1", "Loopback Force IP may remain");

        string fikaLog = string.Join("\n", new[]
        {
            "[Info : Fika] Cached local IPs: 192.168.1.42, 127.0.0.1, 2001:db8:85a3::8a2e:370:7334",
            "[Info : Fika] Listening on [2001:db8::9]:6969 and [::1]:6969",
            "[Info : Fika] Received connection from aabbccddeeff001122334455",
            "[Info : Fika] Queueing profile: BuddyNick, 11223344556677889900aabb",
            "[Info : Fika] (ffeeddccbbaa998877665544) connected with NAT punch",
            "[Info : Fika] Raid Code: SECRET99"
        });
        string scrubbedLog = PrivacyScrubber.ScrubText(fikaLog, ctx, isJson: false);
        assert(!scrubbedLog.Contains("192.168.1.42", StringComparison.Ordinal), "LAN IP in Cached local IPs leaked");
        assert(scrubbedLog.Contains("127.0.0.1", StringComparison.Ordinal), "Loopback IPv4 in Cached local IPs should remain");
        assert(!scrubbedLog.Contains("2001:db8", StringComparison.OrdinalIgnoreCase), "IPv6 address leaked");
        assert(scrubbedLog.Contains("[::1]:6969", StringComparison.Ordinal), "Loopback IPv6 should remain");
        assert(!scrubbedLog.Contains("aabbccddeeff001122334455", StringComparison.OrdinalIgnoreCase), "FIKA peer connection ProfileId leaked");
        assert(!scrubbedLog.Contains("BuddyNick", StringComparison.Ordinal) && !scrubbedLog.Contains("11223344556677889900aabb", StringComparison.OrdinalIgnoreCase), "FIKA Queueing profile leaked");
        assert(!scrubbedLog.Contains("ffeeddccbbaa998877665544", StringComparison.OrdinalIgnoreCase), "FIKA connected peer ProfileId leaked");
        assert(!scrubbedLog.Contains("SECRET99", StringComparison.Ordinal), "FIKA Raid Code leaked");

        // Cross-install sibling SPT roots (shared Player.log / server log), /ws/session/<24hex>, Fika.PingingClient IPs, & FikaServer IDs
        string crossInstallLog = string.Join("\n", new[]
        {
            "[Geometry] Loading Concrete_block_04 from C:/Games/SPT5/EscapeFromTarkov_Data/StreamingAssets\\Acoustics\\foo.xrageo",
            "[Info] Created new launch settings in C:\\Games\\SPT5\\SPT_Runtime\\user\\mods\\fika-server\\assets\\scripts\\6b2dd957fe50cc5e8c5b57ed.bat",
            "Skipped command line argument:C:\\Games\\SPT5\\EscapeFromTarkov.exe",
            "[Info   :Fika.PingingClient] HostResponse Data: IPs: 192.168.1.1; 192.168.1.114; 172.17.16.1; 127.0.0.1, Guid: c23c134f-261b-4cb2-8f3a-09c47656e630, Port: 25565",
            "[Info] [WebSocket Request] /ws/session/6b2aad57d2767585fc94978b",
            "[2026-12-25 03:15:20][Information][FikaServer.Controllers.RaidController] Sent WS FikaHeadlessStartRaid to 6b2dd957fe50cc5e8c5b57ed",
            "[2026-12-25 03:29:23][Information][FikaServer.Services.MatchService] Coop session 6b2dd957fe50cc5e8c5b57ed has ended HostShutdown",
            "[2026-12-25 03:29:23][Information][FikaServer.Services.MatchService] Deleted match [6b2dd957fe50cc5e8c5b57ed]",
            "[2026-12-25 02:49:28][Warning][SPTarkov.Server.Core.Services.Profile.ProfileMigrationService] 6b2dd957fe50cc5e8c5b57ed has a pending profile migration",
            "[Info] Sibling mod path E:\\My Games\\SPT-Dev\\BepInEx\\plugins\\Mod.dll"
        });
        var headlessCtx = new ScrubContext
        {
            UserProfileDir = @"C:\Users\Alice",
            GameRootDir = @"C:\Games\SPT5FIKA",
            ProfileId = "aaaaaaaaaaaaaaaaaaaaaaaa",
            ProfileNickname = "headless_bot",
            MachineName = "ALICE-RIG-01"
        };
        string scrubbedCross = PrivacyScrubber.ScrubText(crossInstallLog, headlessCtx, isJson: false);
        assert(!scrubbedCross.Contains("C:/Games/SPT5/", StringComparison.OrdinalIgnoreCase), $"Sibling forward-slash SPT path leaked: {scrubbedCross}");
        assert(!scrubbedCross.Contains(@"C:\Games\SPT5\", StringComparison.OrdinalIgnoreCase), $"Sibling backslash SPT path leaked: {scrubbedCross}");
        assert(!scrubbedCross.Contains(@"E:\My Games\SPT-Dev\", StringComparison.OrdinalIgnoreCase), $"Sibling spaced SPT path leaked: {scrubbedCross}");
        assert(!scrubbedCross.Contains("6b2aad57d2767585fc94978b", StringComparison.OrdinalIgnoreCase), $"Peer /ws/session/ ProfileId leaked: {scrubbedCross}");
        assert(!scrubbedCross.Contains("6b2dd957fe50cc5e8c5b57ed", StringComparison.OrdinalIgnoreCase), $"FikaServer/migration headless ProfileId leaked: {scrubbedCross}");
        assert(!scrubbedCross.Contains("192.168.1.114", StringComparison.Ordinal) && !scrubbedCross.Contains("172.17.16.1", StringComparison.Ordinal), $"Fika.PingingClient semicolon IP list leaked: {scrubbedCross}");
        assert(scrubbedCross.Contains("127.0.0.1", StringComparison.Ordinal), "Loopback IP in HostResponse Data IPs should be preserved");
        assert(scrubbedCross.Contains("argument:<SPT_ROOT>\\EscapeFromTarkov.exe", StringComparison.Ordinal), "Colon-prefixed sibling exe path must normalize to <SPT_ROOT>\\");
        assert(scrubbedCross.Contains("<SPT_ROOT>/EscapeFromTarkov_Data", StringComparison.Ordinal), "Sibling forward-slash path must normalize to <SPT_ROOT>/");
        assert(scrubbedCross.Contains(@"<SPT_ROOT>\SPT_Runtime", StringComparison.Ordinal), "Sibling backslash path must normalize to <SPT_ROOT>\\");
        assert(scrubbedCross.Contains("/ws/session/<PROFILE_ID>", StringComparison.Ordinal), "/ws/session/<24hex> must redact to /ws/session/<PROFILE_ID>");

        // ReDoS bound test: 20k spaces after Password must complete fast and still scrub following line
        string redosInput = "Password" + new string(' ', 20000) + "not_a_match\nAuthorization: Bearer topSecretJwt123456";
        var sw = Stopwatch.StartNew();
        string redosOut = PrivacyScrubber.ScrubText(redosInput, ctx, isJson: false);
        sw.Stop();
        assert(sw.ElapsedMilliseconds < 200, $"ReDoS check took too long: {sw.ElapsedMilliseconds} ms");
        assert(!redosOut.Contains("topSecretJwt123456", StringComparison.Ordinal), "Following line must still be scrubbed after whitespace burst");
    }

    private static void TestKnownIssuesWave1(Action<bool, string> assert)
    {
        var catalog = KnownIssuesEngine.LoadEmbeddedCatalog();

        // Real TelemetryConfig ordering: [Flight Recorder] Replay Flush Seconds = 60 BEFORE [Hotkeys] Flush Instant Replay = F10
        var sRealOrder = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Name = "ODT-Telemetry", Version = "3.0.2" },
                new() { Guid = "com.rss.realsound", Name = "RealSoundSimulation", Version = "1.2.0" }
            },
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Section = "Flight Recorder", Key = "Replay Flush Seconds", Value = "60", DefaultValue = "60", IsDefault = true },
                new() { Guid = "com.odt.telemetry", Section = "Hotkeys", Key = "Flush Instant Replay", Value = "F10", DefaultValue = "F10", IsDefault = true },
                new() { Guid = "com.rss.realsound", Section = "Audio", Key = "Reload Key", Value = "F10", DefaultValue = "F10", IsDefault = true }
            }
        };
        KnownIssuesEngine.EvaluateInto(sRealOrder, catalog);
        assert(sRealOrder.Findings.Any(f => f.Id == "CONFLICT_F10_HOTKEY"), "CONFLICT_F10_HOTKEY must fire even when Replay Flush Seconds precedes Flush Instant Replay");
        assert(sRealOrder.Findings.Any(f => f.Id == "CONFLICT_F10_REALSOUNDSIMULATION"), "CONFLICT_F10_REALSOUNDSIMULATION must fire with real TelemetryConfig key ordering");

        // Rebound to F9 with Replay Flush Seconds still first -> neither fires
        var sRebound = new BundleSummary
        {
            Mods = sRealOrder.Mods,
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.telemetry", Section = "Flight Recorder", Key = "Replay Flush Seconds", Value = "60", DefaultValue = "60", IsDefault = true },
                new() { Guid = "com.odt.telemetry", Section = "Hotkeys", Key = "Flush Instant Replay", Value = "F9", DefaultValue = "F10", IsDefault = false },
                new() { Guid = "com.rss.realsound", Section = "Audio", Key = "Reload Key", Value = "F10", DefaultValue = "F10", IsDefault = true }
            }
        };
        KnownIssuesEngine.EvaluateInto(sRebound, catalog);
        assert(!sRebound.Findings.Any(f => f.Id == "CONFLICT_F10_HOTKEY"), "CONFLICT_F10_HOTKEY must suppress when Flush Instant Replay = F9");
        assert(!sRebound.Findings.Any(f => f.Id == "CONFLICT_F10_REALSOUNDSIMULATION"), "CONFLICT_F10_REALSOUNDSIMULATION must suppress when Flush Instant Replay = F9");

        // EngineFixes 5.0 (1.0.0) must NOT trigger stale 4.1 Brighter Interiors / FuckThisCulling rules
        var sEf5 = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Name = "EngineFixes", Version = "1.0.0" },
                new() { Guid = "com.test.bi", Name = "Brighter Interiors", Version = "2.0.0" },
                new() { Guid = "com.rootdarkarchon.fuckthisculling", Name = "FuckThisCulling", Version = "2.0.0" }
            }
        };
        KnownIssuesEngine.EvaluateInto(sEf5, catalog);
        assert(!sEf5.Findings.Any(f => f.Id == "CONFLICT_BRIGHTER_INTERIORS_FRAME_ALLOCS"), "EngineFixes 1.0.0 must not false-positive 4.1 Brighter Interiors rule");
        assert(!sEf5.Findings.Any(f => f.Id == "CONFLICT_FTHISCULLING_SHADOWPROXIES"), "EngineFixes 1.0.0 must not false-positive 4.1 FuckThisCulling rule");

        // Fika.Headless + blacklisted plugin -> Critical CONFLICT_FIKA_HEADLESS_INVALID_PLUGIN
        var sHeadless = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.fika.headless", Name = "Fika.Headless", Version = "3.0.0" },
                new() { Guid = "com.Amanda.Graphics", Name = "AmandsGraphics", Version = "1.6.0" }
            }
        };
        KnownIssuesEngine.EvaluateInto(sHeadless, catalog);
        var fHeadless = sHeadless.Findings.FirstOrDefault(f => f.Id == "CONFLICT_FIKA_HEADLESS_INVALID_PLUGIN");
        assert(fHeadless != null && fHeadless.Severity == FindingSeverity.Critical, "Fika.Headless + blacklisted plugin must fire CRITICAL CONFLICT_FIKA_HEADLESS_INVALID_PLUGIN");
    }

    private static void TestCaptureStoreWave1Wave2(Action<bool, string> assert)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "odt_telem_w1w2_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpDir, "snapshots"));
            Directory.CreateDirectory(Path.Combine(tmpDir, "logs"));

            File.WriteAllText(Path.Combine(tmpDir, "status.json"), """
            {
              "captured_at_utc": "2026-12-25T00:00:00Z",
              "status": { "version": "3.0.2", "map": "tarkovstreets", "in_raid": true },
              "session_delta": {
                "baseline_session_id": "20261224-120000_p100",
                "baseline_utc": "2026-12-24T12:00:00Z",
                "baseline_was_clean": true,
                "added_mods": ["com.fika.core 3.0.0"],
                "removed_mods": [],
                "updated_mods": [],
                "changed_config_files": ["com.fika.core.cfg"]
              }
            }
            """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "snapshots", "mods.json"), """
            {
              "mods": [
                { "guid": "com.odt.telemetry", "name": "Telemetry", "version": "3.0.2" }
              ],
              "install_hygiene": {
                "warnings": [
                  "INTEROP_SHADOW_DLL:Newtonsoft.Json.dll",
                  "INTEROP_SHADOW_DLL:System.Buffers.dll"
                ]
              }
            }
            """, new UTF8Encoding(false));

            // Harmless Player-prev.log mentioning il2cpp_gc must NOT trigger PREVIOUS_SESSION_CRASHED
            File.WriteAllText(Path.Combine(tmpDir, "logs", "Player-prev.log"),
                "Initialized il2cpp_gc heap cleanly.\nUnloading 1 Unused Serialized files\n",
                new UTF8Encoding(false));

            using (var cap = CaptureHandle.Open(tmpDir))
            {
                assert(cap.ListFiles("../..").Count == 0, "ListFiles must reject traversal prefixes");
                var sum = cap.BuildSummary();
                var shadowFindings = sum.Findings.Where(f => f.Id.StartsWith("INSTALL_HYGIENE_INTEROP_SHADOW_DLL", StringComparison.Ordinal)).ToList();
                assert(shadowFindings.Count == 2, $"Expected 2 distinct INTEROP_SHADOW_DLL findings, got {shadowFindings.Count}");
                assert(shadowFindings.All(f => f.Severity == FindingSeverity.Critical), "INTEROP_SHADOW_DLL findings must be Critical");
                assert(sum.SessionDelta != null && sum.SessionDelta.AddedMods.Contains("com.fika.core 3.0.0"), "CaptureStore must restore session_delta from status.json");
                assert(!sum.Findings.Any(f => f.Id == "PREVIOUS_SESSION_CRASHED"), "Harmless il2cpp_ substring in Player-prev.log must not trigger PREVIOUS_SESSION_CRASHED");
            }
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestHostWatchAndCli(Action<bool, string> assert)
    {
        // Missing Host must fail 403
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "", null, null, null, "application/json", 0, expectedPort: 7778).StatusCode == 403,
            "Empty Host header must return 403");
        // Wrong Host port must fail 403
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:9999", null, null, null, "application/json", 0, expectedPort: 7778).StatusCode == 403,
            "Mismatched Host port must return 403");
        // IPv6 loopback with matching port must succeed
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "[::1]:7778", null, null, null, "application/json", 16, expectedPort: 7778, hasEntityBody: true).StatusCode == 200,
            "[::1]:7778 must be accepted");
        // Chunked POST (contentLength == -1, hasEntityBody == true) without application/json must fail 415
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "text/plain", -1, expectedPort: 7778, hasEntityBody: true).StatusCode == 415,
            "Chunked POST with non-JSON Content-Type must return 415");

        // '--' sentinel in GetAllPositionals
        var pos = OdtTelemetry.Host.Program.GetAllPositionals(new[] { "--top", "5", "--", "-literal", "--not-a-flag" });
        assert(pos.Count == 2 && pos[0] == "-literal" && pos[1] == "--not-a-flag",
            $"GetAllPositionals must treat args after '--' as positionals, got [{string.Join(", ", pos)}]");
    }

    private static void TestClientNativeInvariants(string modRoot, Action<bool, string> assert)
    {
        string preloaderCs = File.ReadAllText(Path.Combine(modRoot, "Preloader", "CrashPreloader.cs"));
        assert(preloaderCs.Contains("Newtonsoft.Json.dll", StringComparison.Ordinal) && preloaderCs.Contains(".obsolete", StringComparison.Ordinal),
            "CrashPreloader must auto-remove/quarantine stale Newtonsoft.Json.dll");
        assert(preloaderCs.Contains("blackbox_{Environment.ProcessId}.bin", StringComparison.Ordinal),
            "CrashPreloader must use per-PID blackbox filename");

        string targets = File.ReadAllText(Path.Combine(modRoot, "build", "Spt.Common.targets"));
        assert(targets.Contains("_SptObsoleteFiles", StringComparison.Ordinal),
            "Spt.Common.targets SptDeploy must prune obsolete previously deployed files");

        string coreDomain = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CoreDomain.cs"));
        assert(coreDomain.Contains("EnsureConfigMutationAllowed", StringComparison.Ordinal),
            "CoreDomain must guard Telemetry Control Plane config mutations");

        string liveInspector = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LiveInspector.cs"));
        assert(liveInspector.Contains("EnsureInspectWriteAllowed", StringComparison.Ordinal),
            "LiveInspector must guard Telemetry internal assembly & ConfigFile writes");

        string gpuRunner = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"));
        assert(gpuRunner.Contains("Il2CppSymbolResolver.IsHeadlessRuntime()", StringComparison.Ordinal),
            "GpuProbeRunner must gate Start() on IsHeadlessRuntime() (Fika.Headless D3D11 spoof guard)");
        assert(gpuRunner.Contains("patchedDirect", StringComparison.Ordinal) && gpuRunner.Contains("patchedIndirect", StringComparison.Ordinal),
            "GpuProbeRunner must track direct and indirect CommandBuffer.DispatchCompute patches separately");

        string hangWatch = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HangWatchdog.cs"));
        assert(hangWatch.Contains("capExceedsHitch", StringComparison.Ordinal),
            "HangWatchdog must suppress hitch sampling when targetFrameRate cap exceeds hitch threshold");
        assert(hangWatch.Contains("if (Il2CppSymbolResolver.IsHeadlessRuntime()) return false;", StringComparison.Ordinal),
            "HangWatchdog must skip DXGI/NVML queries consistently on headless runtimes");

        string loopbackCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"));
        assert(loopbackCs.Contains("DefaultHeadlessListenPort = 7779", StringComparison.Ordinal)
            && loopbackCs.Contains("ResolveEffectiveStartPort", StringComparison.Ordinal)
            && loopbackCs.Contains("reservedHostWatchPort", StringComparison.Ordinal),
            "LoopbackServer must default headless to port 7779 and skip reservedHostWatchPort during auto-stepping");

        string raidCtrlCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RaidControlDomain.cs"));
        assert(raidCtrlCs.Contains("IsHeadlessRaidStarted", StringComparison.Ordinal)
            && raidCtrlCs.Contains("IsAbstractGameInRaid", StringComparison.Ordinal),
            "RaidControlDomain must handle HeadlessGame status for is_loading and menu/leave_raid");

        string mipCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"));
        assert(mipCs.Contains("status == GameStatus.Started && Il2CppSymbolResolver.IsHeadlessRuntime()", StringComparison.Ordinal)
            && mipCs.Contains("!isHeadless && gpuVramMb > 0", StringComparison.Ordinal),
            "MipStreamingDomain must clear is_loading once HeadlessGame starts and guard VRAM fallback on headless");

        string botsDomain = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "BotsDomain.cs"));
        assert(botsDomain.Contains("IsObservedAI", StringComparison.Ordinal),
            "BotsDomain must detect FikaPlayer.IsObservedAI for Coop peer bots");

        string crashC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_crash.c"));
        assert(crashC.Contains("lookup_runtime_function_lockless", StringComparison.Ordinal),
            "hangwatch_crash.c must provide lockless .pdata binary search");
        assert(crashC.Contains("is_pid_currently_alive", StringComparison.Ordinal),
            "hangwatch_crash.c must check live PID before clobbering sibling blackbox");
        assert(crashC.Contains("g_uef_depth_slots", StringComparison.Ordinal) && crashC.Contains("uef_depth_enter", StringComparison.Ordinal) && !crashC.Contains("TlsAlloc", StringComparison.Ordinal),
            "hangwatch_crash.c must use zero-heap static lock-free UEF depth slots instead of TlsAlloc");

        string nprobeC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_nprobe.c"));
        assert(nprobeC.Contains("ReadProcessMemory(self, (LPCVOID)(uintptr_t)addr, &raw", StringComparison.Ordinal),
            "hangwatch_nprobe.c must use ReadProcessMemory for DEREF1/DEREF2");
        assert(nprobeC.Contains("InterlockedExchange(&g_nprobe.active, 2)", StringComparison.Ordinal),
            "hangwatch_nprobe.c must keep sticky active=2 state on failed OdtNProbe_Stop revert");
        assert(nprobeC.Contains("0x7FE00000ULL", StringComparison.Ordinal) && nprobeC.Contains("far_cave", StringComparison.Ordinal) && nprobeC.Contains("use_far_cave", StringComparison.Ordinal),
            "hangwatch_nprobe.c must search full +/-2046 MB near-RIP window and support 14-byte FF 25 far-cave fallback");
        assert(nprobeC.Contains("NPROBE_FREE_SPAN_RING", StringComparison.Ordinal) && nprobeC.Contains("pending_count", StringComparison.Ordinal) && nprobeC.Contains(".reverted", StringComparison.Ordinal),
            "hangwatch_nprobe.c must use forward-scan downward span ring and per-site revert fallback");

        string benchRunnerCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "BenchRunner.cs"));
        assert(benchRunnerCs.Contains("Il2CppSymbolResolver.IsHeadlessRuntime()", StringComparison.Ordinal),
            "BenchRunner must skip freeze_cam, camera_pan, and screenshots on headless runtimes");

        string liveOrchCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Orchestration", "LiveOrchestrator.cs"));
        assert(liveOrchCs.Contains("out bool isHeadless", StringComparison.Ordinal) && liveOrchCs.Contains("!isHeadless", StringComparison.Ordinal),
            "LiveOrchestrator.RunBenchAndAnalyze must bypass the BattleUI screen gate on headless runtimes");

        assert(coreDomain.Contains("RegisterAction(\"core\", \"mutator\", ActionMutator", StringComparison.Ordinal)
            && coreDomain.Contains("UnwrapMutatorDisplayValue", StringComparison.Ordinal),
            "CoreDomain must expose core/mutator action with SavedConfigState unwrapping and privacy scrubbing");

        string hostProgramCs = File.ReadAllText(Path.Combine(modRoot, "Host", "Program.cs"));
        assert(hostProgramCs.Contains("client.BaseUrl", StringComparison.Ordinal),
            "Host CmdDoctor must report the resolved control plane URL/port");
    }

    private sealed class IntPtrRoundTripDto
    {
        public IntPtr Ptr { get; set; }
        public UIntPtr UPtr { get; set; }
        public System.Reflection.MemberInfo Member { get; set; }
    }

    private static void TestCodeReview302Regressions(string modRoot, Action<bool, string> assert)
    {
        // H1: ReplaySnapshotBundler writes session_delta via TelemetryJson.FromObject(..., SnakeCaseOptions)
        // and CaptureStore must round-trip every field cleanly.
        string tmpDir = Path.Combine(Path.GetTempPath(), "odt_telem_cr302_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpDir, "snapshots"));
            var delta = new SessionDeltaSummary
            {
                BaselineSessionId = "20261224-112233_p42",
                BaselineUtc = "2026-12-24T11:22:33Z",
                BaselineWasClean = true,
                AddedMods = new List<string> { "com.fika.core 3.0.0" },
                RemovedMods = new List<string> { "com.old.mod 1.0.0" },
                UpdatedMods = new List<string> { "com.odt.telemetry 3.0.1 -> 3.0.2" },
                ChangedConfigFiles = new List<string> { "com.fika.core.cfg" }
            };
            string statusJson = TelemetryJson.SerializeIndented(new
            {
                captured_at_utc = "2026-12-25T10:00:00Z",
                status = new { version = "3.0.2", map = "tarkovstreets", in_raid = true },
                session_delta = TelemetryJson.FromObject(delta, TelemetryJson.SnakeCaseOptions)
            });
            File.WriteAllText(Path.Combine(tmpDir, "status.json"), statusJson, new UTF8Encoding(false));

            // L8: Two INTEROP_SHADOW_DLL warnings sharing a long prefix must yield 2 distinct Finding.Ids
            File.WriteAllText(Path.Combine(tmpDir, "snapshots", "mods.json"), """
            {
              "mods": [ { "guid": "com.odt.telemetry", "name": "Telemetry", "version": "3.0.2" } ],
              "install_hygiene": {
                "warnings": [
                  "INTEROP_SHADOW_DLL:Newtonsoft.Json.dll(com.author.ModA)",
                  "INTEROP_SHADOW_DLL:Newtonsoft.Json.dll(com.author.ModB)"
                ]
              }
            }
            """, new UTF8Encoding(false));

            using var cap = CaptureHandle.Open(tmpDir);
            var sum = cap.BuildSummary();
            assert(sum.SessionDelta != null
                && sum.SessionDelta.BaselineSessionId == "20261224-112233_p42"
                && sum.SessionDelta.BaselineWasClean
                && sum.SessionDelta.AddedMods.Contains("com.fika.core 3.0.0")
                && sum.SessionDelta.RemovedMods.Contains("com.old.mod 1.0.0")
                && sum.SessionDelta.UpdatedMods.Contains("com.odt.telemetry 3.0.1 -> 3.0.2")
                && sum.SessionDelta.ChangedConfigFiles.Contains("com.fika.core.cfg"),
                "H1: SessionDeltaSummary serialized with TelemetryJson.FromObject(SnakeCaseOptions) must round-trip through CaptureStore");

            var shadowIds = sum.Findings
                .Where(f => f.Id.StartsWith("INSTALL_HYGIENE_INTEROP_SHADOW_DLL", StringComparison.Ordinal))
                .Select(f => f.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            assert(shadowIds.Count == 2, $"L8: Shared-prefix INTEROP_SHADOW_DLL warnings must yield 2 distinct Finding.Ids, got {shadowIds.Count}");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }

        // H2 + M1: PrivacyScrubber JSON structural regressions & key scrubbing
        foreach (string k in new[] { "session_id", "force_ip", "bind_ip", "host_ip", "server_ip", "remote_ip", "public_ip", "external_ip", "auth_key", "backend_url", "server_url", "authorization", "raid_code" })
            assert(PrivacyScrubber.IsSensitiveConfigKey("Net", k), $"H2: IsSensitiveConfigKey must match snake_case/sensitive key '{k}'");

        var ctx = new ScrubContext
        {
            UserProfileDir = @"C:\Users\Alice",
            GameRootDir = @"D:\Games\SPT5",
            ProfileId = "6b2aad57d2767585fc94978b",
            ProfileNickname = "AlicePMC",
            MachineName = "ALICE-RIG-01"
        };
        string jsonSecrets = """
        {
          "Authorization": "Bearer secretJwt999",
          "session_id": "deadbeef12345678",
          "force_ip": "203.0.113.55",
          "ip": "198.51.100.7",
          "host": "2001:db8::42",
          "ips": ["192.168.1.42", "127.0.0.1"],
          "WebhookUrl": "https://hooks.slack.com/services/T000/B000/SUPERSECRET",
          "RaidCode": "XYZZY99",
          "C:\\Users\\Alice\\secret.txt": "ok",
          "6b2aad57d2767585fc94978b": "ok",
          "baseline_session_id": "20261225-060249_p1234",
          "all_targets": {
            "Assembly-CSharp:EFT.TarkovApplication.LocalGameMatching(TimeAndWeatherSettings, Boolean, CancellationToken)": ["Fika.Core", "SPTushonka SinglePlayer"],
            "Assembly-CSharp:Foo[[Bar, Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]].Run": ["EngineFixes"]
          }
        }
        """;
        string scrubbedJson = PrivacyScrubber.ScrubText(jsonSecrets, ctx, isJson: true);
        using (var doc = JsonDocument.Parse(scrubbedJson))
        {
            var r = doc.RootElement;
            assert(!scrubbedJson.Contains("secretJwt999", StringComparison.Ordinal), "H2: JSON Authorization leaked");
            assert(!scrubbedJson.Contains("deadbeef12345678", StringComparison.Ordinal), "H2: JSON session_id leaked");
            assert(!scrubbedJson.Contains("203.0.113.55", StringComparison.Ordinal), "H2: JSON force_ip leaked");
            assert(!scrubbedJson.Contains("198.51.100.7", StringComparison.Ordinal), "H2: JSON bare ip leaked");
            assert(!scrubbedJson.Contains("2001:db8::42", StringComparison.OrdinalIgnoreCase), "H2: JSON bare IPv6 host leaked");
            assert(!scrubbedJson.Contains("192.168.1.42", StringComparison.Ordinal), "H2: JSON ips[] element leaked");
            assert(r.GetProperty("ips")[1].GetString() == "127.0.0.1", "H2: Loopback IP in ips[] should be preserved");
            assert(r.GetProperty("WebhookUrl").GetString() == "<REDACTED>", $"H2: WebhookUrl must fully redact, got '{r.GetProperty("WebhookUrl").GetString()}'");
            assert(!scrubbedJson.Contains("XYZZY99", StringComparison.Ordinal), "H2: JSON RaidCode leaked");
            assert(!scrubbedJson.Contains("Alice", StringComparison.Ordinal), "M1: JSON object key with user path leaked");
            assert(!scrubbedJson.Contains("6b2aad57d2767585fc94978b", StringComparison.OrdinalIgnoreCase), "M1: JSON object key with ProfileId leaked");
            assert(r.GetProperty("baseline_session_id").GetString() == "20261225-060249_p1234",
                $"Live-fix: baseline_session_id must not be over-redacted, got '{r.GetProperty("baseline_session_id").GetString()}'");
            var at = r.GetProperty("all_targets");
            var owners1 = at.GetProperty("Assembly-CSharp:EFT.TarkovApplication.LocalGameMatching(TimeAndWeatherSettings, Boolean, CancellationToken)");
            assert(owners1[0].GetString() == "Fika.Core" && owners1[1].GetString() == "SPTushonka SinglePlayer",
                "Live-fix: C# method signature key containing CancellationToken must not redact mod names");
            var owners2 = at.GetProperty("Assembly-CSharp:Foo[[Bar, Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]].Run");
            assert(owners2[0].GetString() == "EngineFixes",
                "Live-fix: Assembly-qualified key containing PublicKeyToken must not redact mod names");
        }
        assert(PrivacyScrubber.IsSensitiveConfigKey("Net", "API Key (optional)"),
            "Live-fix: Real config keys with parentheses like 'API Key (optional)' must remain sensitive");
        assert(PrivacyScrubber.IsSensitiveConfigKey(null, "bepinex:com.author.mod:Net:API Key (optional)"),
            "Live-fix: BepInEx mutator target with sensitive key and parentheses must remain sensitive");

        // H3: Plain-text escaped quotes, FIKA 5.0 logs, IPv4-mapped IPv6, file:/// sibling paths
        string h3Logs = string.Join("\n", new[]
        {
            "Authorization=\\\"Bearer escapedTok123\\\", note=\\\"keepMeVisible\\\"",
            "[Info : Fika.PingingClient] Checking 192.168.1.42 which is IPv4",
            "[Info : Fika.PingingClient] Checking 2001:db8::9 which is IPv6",
            "[Info : Fika.PingingClient] Picked candidate 2001:db8::1:25565",
            "[Info : Fika.PingingClient] HostResponse Data: IPs: myhome.duckdns.org; 192.168.1.50; 127.0.0.1, Guid: c23c134f-261b-4cb2-8f3a-09c47656e630, Port: 25565",
            "[Info : Fika] PeerNick (ffeeddccbbaa998877665544) connected with NAT",
            "[Info : FikaServer] Created script for headless profile 6b2dd957fe50cc5e8c5b57ed",
            "[Info : FikaServer] Saved launch settings for 6b2dd957fe50cc5e8c5b57ed",
            "[Info : Fika] 6b2dd957fe50cc5e8c5b57ed has downloaded their profile",
            "[Info : Net] Listening on [::ffff:192.168.1.42]:6969 host=::ffff:192.168.1.42",
            "at Mod.Init() in file:///C:/Games/OtherSPT/BepInEx/plugins/Mod.dll"
        });
        string scrubbedH3 = PrivacyScrubber.ScrubText(h3Logs, ctx, isJson: false);
        assert(!scrubbedH3.Contains("escapedTok123", StringComparison.Ordinal) && scrubbedH3.Contains("keepMeVisible", StringComparison.Ordinal), $"H3: Escaped-quote auth header leaked or over-matched:\n{scrubbedH3}");
        assert(!scrubbedH3.Contains("192.168.1.42", StringComparison.Ordinal), $"H3: Checking IPv4 or IPv4-mapped IPv6 leaked:\n{scrubbedH3}");
        assert(!scrubbedH3.Contains("2001:db8", StringComparison.OrdinalIgnoreCase), $"H3: Checking/Picked IPv6 leaked:\n{scrubbedH3}");
        assert(!scrubbedH3.Contains("myhome.duckdns.org", StringComparison.OrdinalIgnoreCase) && !scrubbedH3.Contains("192.168.1.50", StringComparison.Ordinal), $"H3: HostResponse DDNS/IP leaked:\n{scrubbedH3}");
        assert(scrubbedH3.Contains("127.0.0.1", StringComparison.Ordinal), "H3: Loopback IP in HostResponse should remain");
        assert(!scrubbedH3.Contains("PeerNick", StringComparison.Ordinal) && !scrubbedH3.Contains("ffeeddccbbaa998877665544", StringComparison.OrdinalIgnoreCase), $"H3: FIKA peer username/id leaked:\n{scrubbedH3}");
        assert(!scrubbedH3.Contains("6b2dd957fe50cc5e8c5b57ed", StringComparison.OrdinalIgnoreCase), $"H3: FIKA headless/downloaded profile id leaked:\n{scrubbedH3}");
        assert(!scrubbedH3.Contains("C:/Games/OtherSPT/", StringComparison.OrdinalIgnoreCase) && scrubbedH3.Contains("<SPT_ROOT>/BepInEx/plugins/Mod.dll", StringComparison.Ordinal), $"H3: file:/// sibling SPT path leaked:\n{scrubbedH3}");

        // L7: IntPtr / UIntPtr "0x..." hex read round-trip + object/array Skip()
        var ptrDto = TelemetryJson.Deserialize<IntPtrRoundTripDto>("{\"Ptr\":\"0x1234ABCD\",\"UPtr\":\"0xCAFEBABE\",\"Member\":{\"nested\":[1,2]}}");
        assert(ptrDto != null && ptrDto.Ptr == new IntPtr(0x1234ABCD) && ptrDto.UPtr == new UIntPtr(0xCAFEBABEu) && ptrDto.Member == null,
            "L7: IntPtr/UIntPtr converters must parse 0x hex strings and MemberInfo must skip nested objects cleanly");
        var skipDto = TelemetryJson.Deserialize<IntPtrRoundTripDto>("{\"Ptr\":{\"bad\":1},\"UPtr\":[1,2]}");
        assert(skipDto != null && skipDto.Ptr == IntPtr.Zero && skipDto.UPtr == UIntPtr.Zero,
            "L7: IntPtr/UIntPtr converters must skip unexpected StartObject/StartArray without throwing");

        // M10: Leading global --port & fail-fast invalid --port validation
        string[] norm1 = OdtTelemetry.Host.Program.ParseLeadingGlobalPort(new[] { "--port", "7779", "doctor", "--json" }, out int? lp1);
        assert(lp1 == 7779 && norm1.Length == 2 && norm1[0] == "doctor", "M10: Leading --port 7779 must strip flag and expose port");
        string[] norm2 = OdtTelemetry.Host.Program.ParseLeadingGlobalPort(new[] { "--port=7780", "status" }, out int? lp2);
        assert(lp2 == 7780 && norm2.Length == 1 && norm2[0] == "status", "M10: Leading --port=7780 must strip flag and expose port");
        bool threwOutOfRange = false;
        try { OdtTelemetry.Host.Program.ParseLeadingGlobalPort(new[] { "--port", "77799", "doctor" }, out _); } catch (ArgumentException) { threwOutOfRange = true; }
        assert(threwOutOfRange, "M10: Out-of-range --port 77799 must fail fast with ArgumentException");
        bool threwTrailingBad = false;
        try { OdtTelemetry.Host.Program.ParseExplicitPortOrThrow(new[] { "--port", "abc" }); } catch (ArgumentException) { threwTrailingBad = true; }
        assert(threwTrailingBad, "M10: Non-numeric trailing --port must fail fast with ArgumentException");
        assert(OdtTelemetry.Host.Program.ParseExplicitPortOrThrow(new[] { "logs", "--", "--port", "notaport" }) == null,
            "M10: ParseExplicitPortOrThrow must stop at '--' sentinel");

        // L11: Watch media-type prefix check
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "application/json-evil", 10, expectedPort: 7778, hasEntityBody: true).StatusCode == 415,
            "L11: application/json-evil must be rejected with 415");
        assert(LiveOrchestrator.ValidateWatchRequest(true, "POST", "/trigger", "127.0.0.1:7778", null, null, null, "application/json; charset=utf-8", 10, expectedPort: 7778, hasEntityBody: true).StatusCode == 200,
            "L11: application/json; charset=utf-8 must be accepted with 200");

        // C1, H4, H5, H6, H7, H8, H9, H10, M2-M9, L1-L12 source invariants
        string gpuC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_gpu.c"));
        assert(gpuC.Contains("ring_open", StringComparison.Ordinal) && gpuC.Contains("gpu_close_and_release_ring_locked", StringComparison.Ordinal) && gpuC.Contains("gpu_advance_probe_gen_locked", StringComparison.Ordinal),
            "C1: hangwatch_gpu.c must fence ring_open and advance probe_gen before draining/releasing queries");

        string crashC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_crash.c"));
        assert(crashC.Contains("hdr[2] == (uint32_t)GetCurrentProcessId()", StringComparison.Ordinal),
            "H7: OdtCrash_Init must preserve dirty blackbox when PID is recycled by self");

        string nprobeC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_nprobe.c"));
        assert(nprobeC.Contains("converged", StringComparison.Ordinal) && nprobeC.Contains("SetLastError(saved_err)", StringComparison.Ordinal) && nprobeC.Contains("if (!chain_offsets) chain_len = 0u;", StringComparison.Ordinal),
            "H4/H5/L12: hangwatch_nprobe.c must require STW fixpoint convergence, preserve LastError, and guard NULL chain_offsets");

        string nprobeCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "NativeProbeRunner.cs"));
        assert(nprobeCs.Contains("_revertPending", StringComparison.Ordinal) && nprobeCs.Contains("OdtNProbe_IsActive()", StringComparison.Ordinal),
            "H6: NativeProbeRunner must track sticky revert-pending state via _revertPending and OdtNProbe_IsActive()");

        string leakCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"));
        assert(leakCs.Contains("InspectIl2CppCollection", StringComparison.Ordinal) && leakCs.Contains("GetEnumerator", StringComparison.Ordinal),
            "H9: LeakWatchdogDomain must enumerate Il2CppSystem.Collections.* via InspectIl2CppCollection");

        string pluginCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"));
        assert(pluginCs.Contains("public override bool Unload()", StringComparison.Ordinal) && pluginCs.Contains("com.fika.headless", StringComparison.Ordinal) && pluginCs.Contains("_shutdownDone", StringComparison.Ordinal),
            "M5/L2: Plugin must declare Fika.Headless soft dependency and idempotent ShutdownFromHost / BasePlugin.Unload()");

        string pkgPs1 = File.ReadAllText(Path.Combine(modRoot, "tools", "package.ps1"));
        assert(!pkgPs1.Contains("-Include '*.md'", StringComparison.Ordinal) && !pkgPs1.Contains("-Include '*.xml'", StringComparison.Ordinal),
            "H8: tools/package.ps1 must not pair -LiteralPath with -Include (broken in Windows PowerShell 5.1)");

        string targets = File.ReadAllText(Path.Combine(modRoot, "build", "Spt.Common.targets"));
        assert(targets.Contains("_SptDeletedObsoleteFiles", StringComparison.Ordinal) && targets.Contains("_SptRemainingObsoleteRel", StringComparison.Ordinal),
            "L12: Spt.Common.targets must preserve undeleted obsolete files in .spt-toolchain");

        string ringCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "RingRecorder.cs"));
        assert(ringCs.Contains("if (cam is null || cam.Pointer == IntPtr.Zero) return 3;", StringComparison.Ordinal),
            "L6: RingRecorder.ClassifyCamera must avoid UnityEngine.Object == null boxing");

        string loopbackCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"));
        assert(loopbackCs.Contains("KeyNotFoundException", StringComparison.Ordinal) && loopbackCs.Contains("TimeoutException", StringComparison.Ordinal) && loopbackCs.Contains("_bench.IsRunning", StringComparison.Ordinal),
            "H10: LoopbackServer must map 404/504 and guard /bench/run with 409 conflict checks");

        string eventBusCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "EventBus.cs"));
        assert(eventBusCs.Contains("serialize_error", StringComparison.Ordinal),
            "M2: EventBus.SafeSerialize must emit metadata-preserving fallback with serialize_error");

        string coreCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CoreDomain.cs"));
        string rsCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderStackDomain.cs"));
        assert(coreCs.Contains("handler.GetDisplayValue(target)", StringComparison.Ordinal) && rsCs.Contains("public object GetDisplayValue(string target)", StringComparison.Ordinal),
            "M3: CoreDomain and RenderStackDomain must use IMutatorHandler.GetDisplayValue for human-readable mutator output");
        assert(rsCs.Contains("try { isDay = pbrSky.IsDay; } catch { }", StringComparison.Ordinal),
            "Live-fix: RenderStackDomain.BuildSunState must guard pbrSky.IsDay against Fika.Headless NullReferenceException");
    }
}
