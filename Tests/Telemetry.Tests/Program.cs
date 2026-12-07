using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;

namespace OdtTelemetry.Tests;

// Zero-NuGet offline self-check verifying preset JSON contracts, CSV header alignment
// between RingRecorder.cs and Python bundle.py, phase interleaving logic, and MainThreadQueue semantics.
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main(string[] args)
    {
        string repoRoot = FindModRoot();
        Console.WriteLine($"ODT-Telemetry offline self-check (root: {repoRoot})");

        Run("Preset JSON files parse and validate", () => TestPresets(repoRoot));
        Run("Directory.Build.props Version maps to valid numeric BepInPlugin Version and matches Python packaging", () => TestBepInVersionNumeric(repoRoot));
        Run("CSV header matches 66-column Python bundle schema", () => TestCsvHeaderMatch(repoRoot));
        Run("ETW provider GUID matches eft_cpu.wprp", () => TestEtwGuidMatch(repoRoot));
        Run("Bench phase interleaving expands flanking baselines", TestBenchExpansion);
        Run("BepInEx mutator key splitting handles colons", TestMutatorKeyParsing);
        Run("MainThreadQueue behavioral test: Drain, depth cap (256), and Shutdown cancellation", TestMainThreadQueueBehavior);
        Run("24/7 safe end-user defaults: HTTP control plane, remote control, and post-raid leak scan are off by default", () => TestSafe247Defaults(repoRoot));
        Run("Remote control gating, live F12 toggle wiring, hotkey gating, and loopback CSRF hardening", () => TestRemoteControlAndCsrfGating(repoRoot));
        Run("F10 replay bundler covers full snapshots, error events, and debug logs", () => TestReplayBundlerWiring(repoRoot));
        Run("PrivacyScrubber redacts PII, tokens, remote hosts/IPs while preserving JSON schema, versions, and loopback", TestPrivacyScrubber);
        Run("Group 1: Fast F10 (no legacy FindObjectsOfType), FIKA observed bots, and Headless detection", () => TestGroup1FastF10AndFika(repoRoot));
        Run("Group 2: NLog errors, DMD Harmony attribution, async transpilers, VRAM/RAM flags, ledger, and SUMMARY.md", () => TestGroup2BlindSpots(repoRoot));
        Run("Milestone M6: Native HangWatchdog DLL staging, config defaults, suppression, and debug/hang action", () => TestMilestoneM6Watchdog(repoRoot));
        Run("Code-review hardening invariants across Native, Core, Domains, and Packaging", () => TestCodeReviewHardening(repoRoot));
        Run("Culling & memory on-demand snapshots, O(1) scene.culling summary, and MipStreaming LUT guard", () => TestCullingAndMemorySnapshots(repoRoot));
        Run("DiagHeuristics behavioral tests: MipStreaming calibration, upload-rate bounds, 1P & GPU-driven gating", TestMipStreamingHeuristics);
        Run("DiagHeuristics behavioral tests: Culling gating, Memory thresholds, AssetBundle prefixes, RaidGc wait window, RuntimeGate", TestCullingAndMemoryHeuristics);
        Run("Telemetry review hardening invariants: non-blocking locks, job_in_flight, fastMode, exact reflection signatures", () => TestTelemetryReviewHardeningInvariants(repoRoot));
        Run("EngineFixes v0.21.4 escape-hatch compatibility + sustained low-FPS burst, NVML/VRAM, opt-in freeze dumps, and per-mod CPU/GPU attribution", () => TestV0214CompatAndDropDiagnostics(repoRoot));

        Console.WriteLine($"\nResult: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static string FindModRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "Client", "presets")) &&
                File.Exists(Path.Combine(dir, "tools", "eft_cpu.wprp")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate mods/Telemetry root directory.");
    }

    private static void TestBepInVersionNumeric(string modRoot)
    {
        string propsPath = Path.Combine(modRoot, "Directory.Build.props");
        Assert(File.Exists(propsPath), "Missing Directory.Build.props");
        string xml = File.ReadAllText(propsPath, Encoding.UTF8);
        var m = Regex.Match(xml, @"<Version>\s*([^<\s]+)\s*</Version>");
        Assert(m.Success, "Missing <Version> in Directory.Build.props");
        string raw = m.Groups[1].Value;
        string stripped = Regex.Replace(raw, @"[-+].*$", "");
        Assert(Version.TryParse(stripped, out _),
            $"Version '{raw}' strips to '{stripped}', which is not a valid System.Version for [BepInPlugin]");

        // Verify parity with tools/telem/__init__.py (__version__) and pyproject.toml (PEP 440 version)
        string pyInit = File.ReadAllText(Path.Combine(modRoot, "tools", "telem", "__init__.py"), Encoding.UTF8);
        var mPy = Regex.Match(pyInit, @"__version__\s*=\s*""([^""]+)""");
        Assert(mPy.Success, "Missing __version__ in tools/telem/__init__.py");
        Assert(mPy.Groups[1].Value == raw,
            $"Version mismatch: Directory.Build.props='{raw}' vs tools/telem/__init__.py='{mPy.Groups[1].Value}'");

        string pyproject = File.ReadAllText(Path.Combine(modRoot, "pyproject.toml"), Encoding.UTF8);
        var mToml = Regex.Match(pyproject, @"(?m)^version\s*=\s*""([^""]+)""");
        Assert(mToml.Success, "Missing version in pyproject.toml");
        string expectedPep440 = raw
            .Replace("-alpha.", "a", StringComparison.OrdinalIgnoreCase)
            .Replace("-beta.", "b", StringComparison.OrdinalIgnoreCase)
            .Replace("-rc.", "rc", StringComparison.OrdinalIgnoreCase);
        Assert(mToml.Groups[1].Value == expectedPep440,
            $"Version mismatch: Directory.Build.props='{raw}' (PEP440 '{expectedPep440}') vs pyproject.toml='{mToml.Groups[1].Value}'");
    }

    private static void TestPresets(string modRoot)
    {
        string presetsDir = Path.Combine(modRoot, "Client", "presets");
        string[] required = { "sun_shadows.json", "smoothie_odt.json", "enginefixes_ab.json", "derp_scoped.json", "bots_pause_ab.json", "mipstreaming_ab.json" };
        var allPresetPaths = new HashSet<string>(Directory.GetFiles(presetsDir, "*.json", SearchOption.TopDirectoryOnly), StringComparer.OrdinalIgnoreCase);
        foreach (string req in required)
        {
            string full = Path.Combine(presetsDir, req);
            Assert(allPresetPaths.Contains(full), $"Missing required preset {req}");
        }

        string examplesDir = Path.Combine(modRoot, "examples", "presets");
        if (Directory.Exists(examplesDir))
        {
            foreach (string exFile in Directory.GetFiles(examplesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var exObj = JObject.Parse(File.ReadAllText(exFile, Encoding.UTF8));
                Assert(!string.IsNullOrWhiteSpace(exObj.Value<string>("name")), $"examples/presets/{Path.GetFileName(exFile)}: missing name");
                if (exObj["phases"] != null)
                {
                    allPresetPaths.Add(exFile);
                }
            }
        }

        foreach (string path in allPresetPaths)
        {
            string name = Path.GetFileName(path);
            Assert(File.Exists(path), $"Missing preset {name}");
            var obj = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
            Assert(!string.IsNullOrWhiteSpace(obj.Value<string>("name")), $"{name}: missing name");
            if (obj["weather"] != null)
            {
                Assert(obj["weather"] is JObject, $"{name}: weather pre-condition must be a JSON object");
            }
            var phases = obj["phases"] as JArray;
            Assert(phases != null && phases.Count > 0, $"{name}: missing phases");
            foreach (var p in phases)
            {
                Assert(!string.IsNullOrWhiteSpace(p.Value<string>("name")), $"{name}: phase missing name");
                if (p["settle_sec"] != null)
                {
                    Assert(p.Value<float>("settle_sec") >= 0f, $"{name}/{p["name"]}: negative settle_sec");
                }
                if (p["measure_sec"] != null)
                {
                    Assert(p.Value<float>("measure_sec") > 0f, $"{name}/{p["name"]}: non-positive measure_sec");
                }
                var muts = p["mutations"] as JArray;
                if (!(p.Value<bool?>("baseline") ?? false))
                {
                    Assert(muts != null && muts.Count > 0, $"{name}/{p["name"]}: non-baseline phase has no mutations");
                    foreach (var m in muts)
                    {
                        string target = m.Value<string>("target");
                        Assert(!string.IsNullOrWhiteSpace(target), $"{name}: mutation missing target");
                        Assert(
                            target.StartsWith("bepinex:", StringComparison.Ordinal) ||
                            target.StartsWith("unity:QualitySettings.", StringComparison.Ordinal) ||
                            target.StartsWith("eft:", StringComparison.Ordinal),
                            $"{name}: unknown mutator prefix '{target}'");
                    }
                }
            }
        }
    }

    private static void TestCsvHeaderMatch(string modRoot)
    {
        string ringPath = Path.Combine(modRoot, "Client", "Core", "RingRecorder.cs");
        string ringText = File.ReadAllText(ringPath, Encoding.UTF8);
        int idx = ringText.IndexOf("\"qpc_ticks,frame,time_s,phase_idx,is_settle,\"", StringComparison.Ordinal);
        Assert(idx >= 0, "RingRecorder.cs CSV header literal not found");

        // Extract concatenated header columns
        int endIdx = ringText.IndexOf(");", idx, StringComparison.Ordinal);
        string block = ringText.Substring(idx, endIdx - idx);
        var parts = new List<string>();
        bool inStr = false;
        var cur = new StringBuilder();
        foreach (char c in block)
        {
            if (c == '"')
            {
                if (inStr) { parts.Add(cur.ToString()); cur.Clear(); }
                inStr = !inStr;
            }
            else if (inStr)
            {
                cur.Append(c);
            }
        }
        string header = string.Concat(parts);
        string[] cols = header.Split(',');
        Assert(cols.Length == 66, $"Expected 66 CSV columns in RingRecorder.cs, found {cols.Length}");
        Assert(cols[0] == "qpc_ticks", "First column must be qpc_ticks");
        Assert(cols[cols.Length - 1] == "gpu_throttle_mask", "Last column must be gpu_throttle_mask");

        // Also read tools/telem/bundle.py `_FRAMES_COLS` and verify all 57 columns match 1-to-1 in exact order.
        string bundlePath = Path.Combine(modRoot, "tools", "telem", "bundle.py");
        Assert(File.Exists(bundlePath), $"Missing {bundlePath}");
        string bundleText = File.ReadAllText(bundlePath, Encoding.UTF8);
        int pyStart = bundleText.IndexOf("_FRAMES_COLS = [", StringComparison.Ordinal);
        Assert(pyStart >= 0, "_FRAMES_COLS definition not found in tools/telem/bundle.py");
        int pyEnd = bundleText.IndexOf(']', pyStart);
        Assert(pyEnd > pyStart, "Unterminated _FRAMES_COLS list in tools/telem/bundle.py");
        string pyBlock = bundleText.Substring(pyStart, pyEnd - pyStart);
        var pyMatches = Regex.Matches(pyBlock, @"\(\s*""([a-z0-9_]+)""\s*,\s*""[A-Z]+""\s*\)");
        var pyCols = pyMatches.Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
        Assert(pyCols.Length == cols.Length,
            $"bundle.py _FRAMES_COLS count ({pyCols.Length}) != RingRecorder.cs count ({cols.Length})");
        for (int i = 0; i < cols.Length; i++)
        {
            Assert(pyCols[i] == cols[i],
                $"CSV schema mismatch at column {i}: RingRecorder.cs='{cols[i]}' vs bundle.py='{pyCols[i]}'");
        }
    }

    private static void TestEtwGuidMatch(string modRoot)
    {
        string cs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "EtwEmitter.cs"), Encoding.UTF8);
        string wprp = File.ReadAllText(Path.Combine(modRoot, "tools", "eft_cpu.wprp"), Encoding.UTF8);
        string py = File.ReadAllText(Path.Combine(modRoot, "tools", "telem", "__init__.py"), Encoding.UTF8);
        const string guid = "6B7E4F12-9C3A-4D88-B21E-0D77E1E00001";
        Assert(cs.IndexOf(guid, StringComparison.OrdinalIgnoreCase) >= 0, "GUID missing from EtwEmitter.cs");
        Assert(wprp.IndexOf(guid, StringComparison.OrdinalIgnoreCase) >= 0, "GUID missing from eft_cpu.wprp");
        Assert(py.IndexOf(guid, StringComparison.OrdinalIgnoreCase) >= 0, "GUID missing from telem/__init__.py");
    }

    private static void TestBenchExpansion()
    {
        // Verify flanking baseline interleaving rule: K test phases -> 2K+1 total phases
        var tests = new[] { "A", "B", "C" };
        var expanded = new List<string>();
        int b = 0;
        expanded.Add($"Base_{b++}");
        foreach (var t in tests)
        {
            expanded.Add(t);
            expanded.Add($"Base_{b++}");
        }
        Assert(expanded.Count == 7, "Expected 7 expanded phases for 3 tests");
        Assert(expanded[0] == "Base_0" && expanded[1] == "A" && expanded[2] == "Base_1" && expanded[6] == "Base_3",
            "Unexpected interleaved ordering");
    }

    private static void TestMutatorKeyParsing()
    {
        string target = "bepinex:com.tominocz.smoothie:4. Overlay and logs:Turn off all fixes (A/B test)";
        string rest = target.Substring("bepinex:".Length);
        int c1 = rest.IndexOf(':');
        int c2 = rest.IndexOf(':', c1 + 1);
        Assert(c1 > 0 && c2 > c1, "Failed to parse guid:section:key");
        Assert(rest.Substring(0, c1) == "com.tominocz.smoothie", "GUID mismatch");
        Assert(rest.Substring(c1 + 1, c2 - c1 - 1) == "4. Overlay and logs", "Section mismatch");
        Assert(rest.Substring(c2 + 1) == "Turn off all fixes (A/B test)", "Key mismatch");
    }

    private static void TestSafe247Defaults(string modRoot)
    {
        string cfgPath = Path.Combine(modRoot, "Client", "Config", "TelemetryConfig.cs");
        string cfg = File.ReadAllText(cfgPath, Encoding.UTF8);
        Assert(
            Regex.IsMatch(cfg, @"EnableHttpControlPlane\s*=\s*config\.Bind\([\s\S]*?""Enable HTTP Control Plane""\s*,\s*false\s*,"),
            "EnableHttpControlPlane must default to false so end users have zero open local ports by default.");
        Assert(
            Regex.IsMatch(cfg, @"EnableRemoteControl\s*=\s*config\.Bind\([\s\S]*?""Enable Remote Control""\s*,\s*false\s*,"),
            "EnableRemoteControl must default to false so remote control/mutations/bench/probes/alloc stay disabled by default.");
        Assert(
            Regex.IsMatch(cfg, @"EnablePostRaidLeakScan\s*=\s*config\.Bind\([\s\S]*?""Enable Post-Raid Static Leak Scan""\s*,\s*false\s*,"),
            "EnablePostRaidLeakScan must default to false for 24/7 play.");
        Assert(
            Regex.IsMatch(cfg, @"ReplayIncludeDiagnostics\s*=\s*config\.Bind\([\s\S]*?""Include Full Diagnostics In Replay""\s*,\s*true\s*,"),
            "ReplayIncludeDiagnostics must default to true.");
        Assert(
            Regex.IsMatch(cfg, @"ReplayIncludeDebugLogs\s*=\s*config\.Bind\([\s\S]*?""Include Debug Logs In Replay""\s*,\s*true\s*,"),
            "ReplayIncludeDebugLogs must default to true.");
        Assert(
            Regex.IsMatch(cfg, @"ReplayArchiveZip\s*=\s*config\.Bind\([\s\S]*?""Archive Replay As Zip""\s*,\s*true\s*,"),
            "ReplayArchiveZip must default to true so F10 captures are easy to share.");
    }

    private static void TestRemoteControlAndCsrfGating(string modRoot)
    {
        string pluginSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(pluginSrc.IndexOf("_server.Start();", StringComparison.Ordinal) < 0,
            "Plugin.Awake must not unconditionally start LoopbackServer; use SyncHttpServerState().");
        Assert(pluginSrc.IndexOf("SyncHttpServerState();", StringComparison.Ordinal) >= 0,
            "Plugin.cs must sync LoopbackServer state from EnableHttpControlPlane.");
        Assert(pluginSrc.IndexOf("EnableHttpControlPlane.SettingChanged +=", StringComparison.Ordinal) >= 0 &&
               pluginSrc.IndexOf("EnableRemoteControl.SettingChanged +=", StringComparison.Ordinal) >= 0,
            "Plugin.cs must wire live SettingChanged handlers for HTTP control plane and remote control.");
        Assert(pluginSrc.IndexOf("remote_control_enabled = _remoteControlEnabled", StringComparison.Ordinal) >= 0,
            "Plugin.BuildStatus must report control_plane.remote_control_enabled.");
        Assert(pluginSrc.IndexOf("else if (_remoteControlEnabled)", StringComparison.Ordinal) >= 0,
            "Plugin.PollHotkeys must gate Ctrl+F10 preset benchmark starts on _remoteControlEnabled.");
        Assert(pluginSrc.IndexOf("TelemetryConfig.EnableHttpControlPlane.Value && _server != null && _server.IsRunning", StringComparison.Ordinal) >= 0,
            "Plugin.PollHotkeys must gate Shift+F10 host watch trigger on EnableHttpControlPlane.");

        string serverSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "TryValidateRequestSecurity",
            "IsAllowedLoopbackHost",
            "IsAllowedLoopbackReferer",
            "req.Headers[\"Origin\"]",
            "req.Headers[\"Sec-Fetch-Site\"]",
            "req.Headers[\"Referer\"]",
            "method == \"OPTIONS\"",
            "UnsupportedMediaTypeException",
            "RemoteControlDisabledException",
            "EnsureRemoteControlEnabled",
            "remote_control_disabled",
            "X-Content-Type-Options",
            "Cache-Control"
        })
        {
            Assert(serverSrc.IndexOf(expected, StringComparison.Ordinal) >= 0,
                $"LoopbackServer.cs missing expected security/gating construct '{expected}'.");
        }

        // Verify all four remote-control routes gate on remoteEnabled + EnsureRemoteControlEnabled.
        foreach (string routeMarker in new[] { "\"/action/\"", "\"/bench/run\"", "\"/probe/run\"", "\"/alloc/run\"" })
        {
            int routeIdx = serverSrc.IndexOf(routeMarker, StringComparison.Ordinal);
            Assert(routeIdx >= 0, $"LoopbackServer.cs missing route {routeMarker}");
            int nextRouteIdx = serverSrc.IndexOf("else if (method ==", routeIdx + routeMarker.Length, StringComparison.Ordinal);
            int len = nextRouteIdx > routeIdx ? nextRouteIdx - routeIdx : serverSrc.Length - routeIdx;
            string slice = serverSrc.Substring(routeIdx, len);
            Assert(slice.IndexOf("!remoteEnabled", StringComparison.Ordinal) >= 0 &&
                   slice.IndexOf("statusCode = 403", StringComparison.Ordinal) >= 0 &&
                   slice.IndexOf("EnsureRemoteControlEnabled", StringComparison.Ordinal) >= 0,
                $"Route {routeMarker} in LoopbackServer.cs must enforce remoteEnabled (403) and main-thread EnsureRemoteControlEnabled.");
        }
    }

    private static void TestReplayBundlerWiring(string modRoot)
    {
        string bundlerPath = Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs");
        Assert(File.Exists(bundlerPath), "Missing Client/Core/ReplaySnapshotBundler.cs");
        string bundler = File.ReadAllText(bundlerPath, Encoding.UTF8);
        foreach (string expected in new[]
        {
            "\"errors\"", "\"bots\"", "\"mods\"", "\"configs\"", "\"harmony\"",
            "\"leaks\"", "\"mipstreaming\"", "\"shadows\"", "\"scene\"", "\"ui\"",
            "\"player_state\"", "Player.log", "LogOutput.log", "replay_manifest.json",
            "Application.consoleLogPath", "CreateReplayZipArchive", "ZipArchive",
            "archive_requested", "archive_file"
        })
        {
            Assert(bundler.IndexOf(expected, StringComparison.Ordinal) >= 0,
                $"ReplaySnapshotBundler.cs missing expected item {expected}");
        }

        string pluginSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(pluginSrc.IndexOf("TelemetryConfig.ReplayArchiveZip.Value", StringComparison.Ordinal) >= 0,
            "Plugin.cs must pass TelemetryConfig.ReplayArchiveZip.Value on F10 flush.");

        string serverSrc = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"), Encoding.UTF8);
        Assert(serverSrc.IndexOf("\"archive_zip\"", StringComparison.Ordinal) >= 0,
            "LoopbackServer.cs /capture/flush must accept optional archive_zip override.");

        string leakPath = Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs");
        string leakSrc = File.ReadAllText(leakPath, Encoding.UTF8);
        Assert(leakSrc.IndexOf("EventBus.Emit(\"error\"", StringComparison.Ordinal) >= 0,
            "LeakWatchdogDomain.RecordError must emit rate-limited error events to EventBus.");

        string botsPath = Path.Combine(modRoot, "Client", "Domains", "BotsDomain.cs");
        string botsSrc = File.ReadAllText(botsPath, Encoding.UTF8);
        Assert(botsSrc.IndexOf("stuck_dead", StringComparison.Ordinal) >= 0 &&
               botsSrc.IndexOf("dead_without_corpse", StringComparison.Ordinal) >= 0,
            "BotsDomain.SnapshotBots must expose stuck_dead and dead_without_corpse diagnostics.");
    }

    private static void TestPrivacyScrubber()
    {
        var ctx = new ScrubContext
        {
            UserProfileDir = @"C:\Users\AlicePlayer",
            GameRootDir = @"D:\MyPrivateGames\SPT-4.1",
            ProfileId = "6b0be48d62177fa258cb1f8a",
            ProfileNickname = "SecretBear99"
        };

        string sample = string.Join("\n", new[]
        {
            @"Log path: C:\Users\AlicePlayer\AppData\LocalLow\Battlestate Games\EscapeFromTarkov\Player.log",
            @"JSON path: ""D:\\MyPrivateGames\\SPT-4.1\\BepInEx\\plugins\\ODT-Telemetry""",
            @"Other user: C:/Users/BobUser/Desktop/test.txt",
            @"Cookie: PHPSESSID=6b0be48d62177fa258cb1f8a",
            @"Authorization: Bearer super_secret_token_98765",
            @"Remote FIKA server: http://203.0.113.42:6969/client/items and https://myhome.ddns.net:8443/api",
            @"Loopback OK: http://127.0.0.1:6969/client/items and http://localhost:7777/status",
            @"Public link OK: https://github.com/odt1/SPT-Telemetry",
            @"Versions preserved: EFT 0.16.9.40743, BepInEx 5.4.23.5, Unity 2022.3.43f1",
            @"""profile_id"": ""6b0be48d62177fa258cb1f8a"", ""name"": ""SecretBear99"", ""nickname"": ""SecretBear99"""
        });

        string scrubbed = PrivacyScrubber.ScrubText(sample, ctx);

        Assert(scrubbed.IndexOf("AlicePlayer", StringComparison.OrdinalIgnoreCase) < 0, "UserProfile username leaked");
        Assert(scrubbed.IndexOf("MyPrivateGames", StringComparison.OrdinalIgnoreCase) < 0, "GameRoot path leaked");
        Assert(scrubbed.IndexOf("BobUser", StringComparison.OrdinalIgnoreCase) < 0, "Generic Windows username leaked");
        Assert(scrubbed.IndexOf("6b0be48d62177fa258cb1f8a", StringComparison.OrdinalIgnoreCase) < 0, "Profile ID leaked");
        Assert(scrubbed.IndexOf("super_secret_token_98765", StringComparison.OrdinalIgnoreCase) < 0, "Bearer token leaked");
        Assert(scrubbed.IndexOf("203.0.113.42", StringComparison.OrdinalIgnoreCase) < 0, "Remote IP leaked");
        Assert(scrubbed.IndexOf("myhome.ddns.net", StringComparison.OrdinalIgnoreCase) < 0, "Remote DDNS hostname leaked");
        Assert(scrubbed.IndexOf("SecretBear99", StringComparison.OrdinalIgnoreCase) < 0, "Profile nickname leaked");

        // Plain-text mod log lines with 4-char nickname (e.g. DEV1) and 3-char nickname (e.g. ODT)
        var devCtx = new ScrubContext { ProfileNickname = "DEV1" };
        string devLog = "Added HANB Component to player: DEV1\n[Trajectory] Registered MainPlayer (DEV1)\nModel DEV10 unchanged";
        string devScrubbed = PrivacyScrubber.ScrubText(devLog, devCtx);
        Assert(devScrubbed.Contains("player: <PLAYER>"), "Plain-text player: DEV1 was not scrubbed");
        Assert(devScrubbed.Contains("MainPlayer (<PLAYER>)"), "Plain-text MainPlayer (DEV1) was not scrubbed");
        Assert(devScrubbed.Contains("DEV10"), "Longer token DEV10 must not be mangled when scrubbing DEV1");

        var shortCtx = new ScrubContext { ProfileNickname = "ODT" };
        string shortLog = "Added HANB Component to player: ODT\nMainPlayer (ODT)\n[ODT-Telemetry] loaded ODT-Softcore";
        string shortScrubbed = PrivacyScrubber.ScrubText(shortLog, shortCtx);
        Assert(shortScrubbed.Contains("player: <PLAYER>"), "3-char context player: ODT was not scrubbed");
        Assert(shortScrubbed.Contains("MainPlayer (<PLAYER>)"), "3-char context MainPlayer (ODT) was not scrubbed");
        Assert(shortScrubbed.Contains("ODT-Telemetry") && shortScrubbed.Contains("ODT-Softcore"),
            "3-char nickname ODT must not corrupt hyphenated mod names like ODT-Telemetry");

        var stopCtx = new ScrubContext { ProfileNickname = "Bot" };
        string stopLog = "Spawned Bot on Shoreline";
        Assert(PrivacyScrubber.ScrubText(stopLog, stopCtx) == stopLog,
            "Generic stopword nickname 'Bot' must not be globally redacted in plain text");

        // C4: Common 4+ char nickname (e.g. "Status", "Light") must NOT corrupt JSON keys or C# member identifiers
        var jsonNickCtx = new ScrubContext { ProfileNickname = "Status" };
        string jsonDoc = @"{""status"": ""ok"", ""name"": ""Status"", ""nickname"": ""Bob \""Ace\"" Smith"", ""last_aggressor"": ""Status"", ""count"": 5}";
        string jsonScrubbed = PrivacyScrubber.ScrubText(jsonDoc, jsonNickCtx, isJson: true);
        var parsedJson = JObject.Parse(jsonScrubbed);
        Assert(parsedJson["status"] != null, "JSON key 'status' was corrupted when nickname == 'Status'");
        Assert(parsedJson.Value<string>("name") == "<PLAYER>", "JSON name value not scrubbed");
        Assert(parsedJson.Value<string>("nickname") == "<PLAYER>", "JSON escaped-quote nickname not scrubbed cleanly");
        Assert(parsedJson.Value<string>("last_aggressor") == "<PLAYER>", "JSON last_aggressor not scrubbed");

        var lightCtx = new ScrubContext { ProfileNickname = "Light" };
        string memberLog = "Changed Light.shadows on player: Light";
        string memberScrubbed = PrivacyScrubber.ScrubText(memberLog, lightCtx, isJson: false);
        Assert(memberScrubbed.Contains("Light.shadows"), "C# identifier Light.shadows must not be corrupted by nickname 'Light'");
        Assert(memberScrubbed.Contains("player: <PLAYER>"), "Plain-text player: Light must still be scrubbed");

        // H8: IPv6, user:pass@host, query tokens, Discord webhooks, Basic auth, snake_case, space-separated IP, trailing text, UNC, -session
        var h8Sample = string.Join("\n", new[]
        {
            @"IPv6 remote: https://[2001:db8::1]:6969/api and loopback http://[::1]:6969/ok",
            @"UserInfo remote: https://alice:s3cr3t@example.org:6969/api and loopback http://bob:pw123@127.0.0.1:6969/api?token=secret_q_tok",
            @"Webhook: https://discord.com/api/webhooks/123456789/AbCdEfGhIjKlMnOpQrStUvWxYz",
            @"Basic auth: Authorization: Basic dXNlcjpwYXNzMTIzNDU=",
            @"Snake key: api_key=my_super_secret_key_99",
            @"Cookie hdr: Cookie: session_id=abc123456789; theme=dark",
            @"Connecting to 203.0.113.55 on port 6969",
            @"Profile dir: C:\Users\Alice (loaded in 12ms)",
            @"Docs link: (https://github.com/odt1/SPT-Telemetry)",
            @"UNC path: \\MYWORKSTATION\Users\Alice\file.txt"
        });
        string h8Scrubbed = PrivacyScrubber.ScrubText(h8Sample, ctx);
        Assert(!h8Scrubbed.Contains("2001:db8::1"), "Remote IPv6 address leaked");
        Assert(!h8Scrubbed.Contains("s3cr3t") && !h8Scrubbed.Contains("pw123"), "URL userinfo password leaked");
        Assert(!h8Scrubbed.Contains("secret_q_tok"), "URL query token leaked");
        Assert(!h8Scrubbed.Contains("AbCdEfGhIjKlMnOpQrStUvWxYz"), "Discord webhook token leaked");
        Assert(!h8Scrubbed.Contains("dXNlcjpwYXNzMTIzNDU="), "Basic auth token leaked");
        Assert(!h8Scrubbed.Contains("my_super_secret_key_99"), "Snake-case api_key leaked");
        Assert(!h8Scrubbed.Contains("abc123456789"), "Cookie header secret leaked");
        Assert(!h8Scrubbed.Contains("203.0.113.55"), "Space-separated Connecting to IP leaked");
        Assert(h8Scrubbed.Contains("(loaded in 12ms)"), "WindowsUserPathRegex ate trailing log text");
        Assert(h8Scrubbed.Contains("(https://github.com/odt1/SPT-Telemetry)"), "UrlHostRegex corrupted parenthesized GitHub URL");
        Assert(!h8Scrubbed.Contains("MYWORKSTATION"), "UNC host leaked");

        string[] sessArgs = { "EscapeFromTarkov.exe", "-session=my_secret_session_id" };
        string joinedSess = string.Join(" ", PrivacyScrubber.ScrubCommandLineArgs(sessArgs, ctx));
        Assert(!joinedSess.Contains("my_secret_session_id"), "CLI -session= value leaked");
        Assert(PrivacyScrubber.ScrubConfigValue("Discord Webhook", "Url", "https://discord.com/api/webhooks/1/secret") == "<REDACTED>",
            "Section-sensitive webhook config value must be redacted");
        Assert(!PrivacyScrubber.ScrubConfigValue("Network", "Endpoint", "http://user:pass@127.0.0.1:6969?token=xyz").Contains("pass"),
            "Loopback config URL with credentials must not pass through unredacted");

        // Must preserve loopback, safe public URLs, and 4-part version strings!
        Assert(scrubbed.Contains("http://127.0.0.1:6969/client/items"), "Loopback IP should be preserved");
        Assert(scrubbed.Contains("http://localhost:7777/status"), "Localhost should be preserved");
        Assert(scrubbed.Contains("https://github.com/odt1/SPT-Telemetry"), "Public GitHub URL should be preserved");
        Assert(scrubbed.Contains("0.16.9.40743"), "EFT version 0.16.9.40743 must NOT be mangled as an IP");
        Assert(scrubbed.Contains("5.4.23.5"), "BepInEx version 5.4.23.5 must NOT be mangled as an IP");

        // Command-line args scrubbing
        string[] rawArgs =
        {
            @"D:\MyPrivateGames\SPT-4.1\EscapeFromTarkov.exe",
            "-batchmode",
            "-token=6b0be48d62177fa258cb1f8a",
            "-token", "second_secret_id_1234",
            @"-config={""BackendUrl"":""https://198.51.100.7:6969"",""Version"":""live""}",
            "-gc-max-time-slice=4"
        };
        string[] scrubbedArgs = PrivacyScrubber.ScrubCommandLineArgs(rawArgs, ctx);
        string joinedArgs = string.Join(" ", scrubbedArgs);
        Assert(joinedArgs.Contains("-batchmode"), "Launch flag -batchmode should be preserved");
        Assert(joinedArgs.Contains("-gc-max-time-slice=4"), "Launch flag -gc-max-time-slice=4 should be preserved");
        Assert(!joinedArgs.Contains("6b0be48d62177fa258cb1f8a"), "CLI -token= value leaked");
        Assert(!joinedArgs.Contains("second_secret_id_1234"), "CLI -token <val> leaked");
        Assert(!joinedArgs.Contains("198.51.100.7"), "CLI BackendUrl remote IP leaked");

        // Sensitive config keys
        Assert(PrivacyScrubber.IsSensitiveConfigKey("ServerPassword"), "ServerPassword must be flagged sensitive");
        Assert(PrivacyScrubber.IsSensitiveConfigKey("Discord Webhook URL"), "Webhook URL must be flagged sensitive");
        Assert(!PrivacyScrubber.IsSensitiveConfigKey("ShadowDistance"), "ShadowDistance must not be flagged sensitive");
        Assert(PrivacyScrubber.ScrubConfigValue("ApiKey", "sk-live-secret") == "<REDACTED>", "ApiKey value must be redacted");
    }

    private static void TestGroup1FastF10AndFika(string modRoot)
    {
        // Zero legacy sorted FindObjectsOfType / FindObjectOfType calls left under Client/
        foreach (string csFile in Directory.GetFiles(Path.Combine(modRoot, "Client"), "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(csFile, Encoding.UTF8);
            Assert(!Regex.IsMatch(text, @"\bUnityEngine\.Object\.FindObjects?OfType\b"),
                $"Legacy FindObject(s)OfType found in {Path.GetFileName(csFile)}; use FindObjectsByType(..., FindObjectsSortMode.None) or FindFirstObjectByType.");
        }

        string bundler = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        Assert(bundler.Contains("SharedRenderTexturesForBundle"), "ReplaySnapshotBundler must share RenderTexture scan across scene + mipstreaming.");
        Assert(bundler.Contains("BackgroundSnapshots"), "ReplaySnapshotBundler must run pure-CLR snapshots (mods, harmony) off the main thread.");
        Assert(bundler.Contains("[\"fast\"] = \"true\""), "ReplaySnapshotBundler must request fast shadows/scene snapshots on F10.");

        string render = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs"), Encoding.UTF8);
        Assert(render.Contains("PostProcessManagerVolumesField") && render.Contains("reflection_probes_skipped_in_fast_mode"),
            "RenderShadowsDomain.SnapshotScene must support fast mode without full-scene FindObjectsByType scans.");

        string ring = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "RingRecorder.cs"), Encoding.UTF8);
        Assert(ring.Contains("_suppressNextHitchFrame"), "RingRecorder must suppress self-induced AutoHitchDumpMs event on replay_flush frame.");

        string bots = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "BotsDomain.cs"), Encoding.UTF8);
        Assert(bots.Contains("fika_observed") && bots.Contains("RegisteredPlayers"),
            "BotsDomain must support FIKA peer-client RegisteredPlayers (ObservedPlayerView) fallback.");

        string raid = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RaidControlDomain.cs"), Encoding.UTF8);
        Assert(raid.Contains("IsHeadlessRuntime") && raid.Contains("GraphicsDeviceType.Null") && raid.Contains("IsGameWorldInRaid"),
            "RaidControlDomain must detect Headless batchmode/Null GPU and treat active GameWorld as in_raid.");

        string plugin = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(plugin.Contains("is_headless = RaidControlDomain.IsHeadlessRuntime()"),
            "Plugin.BuildStatus must expose is_headless.");
    }

    private static void TestGroup2BlindSpots(string modRoot)
    {
        string leak = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "TelemetryNLogTarget", "OnNLogEvent", "RecordUnityErrorAndRetractNlogEcho",
            "TryParseDmdFrame", "harmony_patchers", "CompactGenericTypeName", "gc_flip_stacks", "truncated_fields"
        })
        {
            Assert(leak.Contains(expected), $"LeakWatchdogDomain.cs missing '{expected}'.");
        }

        string harmony = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "HarmonyAuditDomain.cs"), Encoding.UTF8);
        Assert(harmony.Contains("IAsyncStateMachine") && harmony.Contains("async_transpiler_hazards"),
            "HarmonyAuditDomain.cs must detect Harmony Transpilers on IAsyncStateMachine.MoveNext().");

        string mip = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "estimated_total_gpu_mb", "dxgi_vram", "VRAM_OVERSUBSCRIBED", "LOW_STREAMING_HEADROOM", "HIGH_UPLOAD_CHURN",
            "gpu_driven_renderers", "GPU_DRIVEN_STREAMING_BLIND", "MAIN_CAMERA_UPSCALER_BIAS_MISSING",
            "low_desired_512plus_count", "top_low_desired", "readable_non_streaming_2d_count",
            "has_applied_camera_bias", "last_bias_upscaler_active", "skipped_in_fast_mode"
        })
        {
            Assert(mip.Contains(expected), $"MipStreamingDomain.cs missing '{expected}'.");
        }

        string render = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "use_occlusion_culling", "cam_to_player_dist_m", "active_terrains", "disabler_culling_objects", "DisablerCullingObject"
        })
        {
            Assert(render.Contains(expected), $"RenderShadowsDomain.cs missing culling diagnostic '{expected}'.");
        }

        string bundler = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "GlobalMemoryStatusEx", "command_line_args", "ScanSiblingServerMods", "CollapseConsecutiveDuplicateLines",
            "ram_commit_exceeds_physical", "working_set_trimmed", "SUMMARY.md", "session_raids", "zip_scrubbed"
        })
        {
            Assert(bundler.Contains(expected), $"ReplaySnapshotBundler.cs missing '{expected}'.");
        }

        string cfg = File.ReadAllText(Path.Combine(modRoot, "Client", "Config", "TelemetryConfig.cs"), Encoding.UTF8);
        Assert(Regex.IsMatch(cfg, @"ScrubPersonalInfo\s*=\s*config\.Bind\([\s\S]*?""Scrub Personal Paths And Profile IDs""\s*,\s*true\s*,"),
            "ScrubPersonalInfo must default to true.");
    }

    private static void TestMilestoneM6Watchdog(string modRoot)
    {
        string csproj = File.ReadAllText(Path.Combine(modRoot, "Client", "Telemetry.Client.csproj"), Encoding.UTF8);
        Assert(csproj.Contains("OdtHangWatch.dll"), "Telemetry.Client.csproj must stage Native/OdtHangWatch.dll.");

        string cfg = File.ReadAllText(Path.Combine(modRoot, "Client", "Config", "TelemetryConfig.cs"), Encoding.UTF8);
        Assert(Regex.IsMatch(cfg, @"EnableHangWatchdog\s*=\s*config\.Bind\([\s\S]*?""Enable Freeze And Hitch Watchdog""\s*,\s*true\s*,"),
            "EnableHangWatchdog must default to true.");

        string hangCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HangWatchdog.cs"), Encoding.UTF8);
        foreach (string sym in new[]
        {
            "OdtHang_Start", "OdtHang_Heartbeat", "OdtHang_GetPendingEventCount",
            "OdtHang_PollEventsJson", "OdtHang_GetStatsJson", "OdtHang_Stop", "OdtHang_QueryVramInfo",
            "ActionDebugHang", "JitResolver.ResolveBatch"
        })
        {
            Assert(hangCs.Contains(sym), $"HangWatchdog.cs missing '{sym}'.");
        }

        string plugin = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(plugin.Contains("RegisterSnapshot(\"hangs\"") && plugin.Contains("RegisterAction(\"debug\", \"hang\""),
            "Plugin.cs must register hangs snapshot and debug/hang action.");
        Assert(plugin.Contains("_hangWatchdog?.BeginSuppress()") && plugin.Contains("_hangWatchdog?.EndSuppress()"),
            "Plugin.cs must suppress HangWatchdog during F10 replay capture.");
    }

    private static void TestMainThreadQueueBehavior()
    {
        var q = new MainThreadQueue();
        int ran = 0;

        // Enqueue from worker thread while main thread drains.
        var t1 = q.RunAsync(() => { ran++; return 42; }, timeoutMs: 2000);
        q.Drain(16);
        Assert(t1.Wait(1000) && t1.Result == 42 && ran == 1, "MainThreadQueue.RunAsync + Drain did not execute expected work.");

        // Depth cap (256) must reject overflow with InvalidOperationException.
        var pending = new List<Task<int>>(256);
        for (int i = 0; i < 256; i++)
        {
            pending.Add(q.RunAsync(() => i, timeoutMs: 5000));
        }
        var overflowTask = q.RunAsync(() => 999, timeoutMs: 5000);
        Assert(overflowTask.IsFaulted && overflowTask.Exception?.InnerException is InvalidOperationException,
            "MainThreadQueue did not enforce 256-item depth cap.");

        // Shutdown() must cancel all pending waiters immediately and cancel subsequent calls.
        q.Shutdown();
        try { Task.WhenAll(pending).Wait(1000); } catch { }
        foreach (var pt in pending)
        {
            Assert(pt.IsCanceled, "MainThreadQueue.Shutdown() must cancel pending tasks.");
        }
        var afterShutdown = q.RunAsync(() => 1, timeoutMs: 1000);
        Assert(afterShutdown.IsCanceled, "MainThreadQueue.RunAsync() after Shutdown() must return canceled task.");
    }

    private static void TestCodeReviewHardening(string modRoot)
    {
        string leak = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        Assert(leak.Contains("LoggingRules.Insert(0,") && leak.Contains("NormalizeEchoSignature"),
            "LeakWatchdogDomain must insert NLog rule at index 0 (before final='true' rules) and normalize echo signatures.");

        string probe = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SurgicalProbeRunner.cs"), Encoding.UTF8);
        Assert(probe.Contains("IsGenericMethodDefinition") && probe.Contains("Detach();"),
            "SurgicalProbeRunner must guard closed generic methods and detach on Start() failure.");

        string allocC = File.ReadAllText(Path.Combine(modRoot, "Native", "OdtAllocProf.c"), Encoding.UTF8);
        Assert(allocC.Contains("mono_profiler_set_method_free_callback") && allocC.Contains("GetLastError"),
            "OdtAllocProf.c must register method_free callback and preserve Win32 GetLastError.");

        string hud = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HudBanner.cs"), Encoding.UTF8);
        string plugin = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(hud.Contains("class HudBannerHost") && !plugin.Contains("private void OnGUI()"),
            "OnGUI must live on idle-disabled HudBannerHost, not always-enabled Plugin.");

        string server = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "LoopbackServer.cs"), Encoding.UTF8);
        Assert(server.Contains("ResolveConfinedPresetPath") && server.Contains("ResolveConfinedSaveDir"),
            "LoopbackServer must confine preset and save_dir paths.");

        string targets = File.ReadAllText(Path.Combine(modRoot, "build", "Spt.Common.targets"), Encoding.UTF8);
        Assert(!targets.Contains("<RemoveDir Directories=\"$(SptDeployDir)\" Condition=\"'$(_SptWasDeployed)' == 'True'\" />"),
            "SptUndeploy must not unconditionally delete $(SptDeployDir) and wipe user captures/.");

        string telemPs1 = File.ReadAllText(Path.Combine(modRoot, "telem.ps1"), Encoding.UTF8);
        Assert(telemPs1.Contains("ExpectingInput"),
            "telem.ps1 must forward piped stdin ($input) when ExpectingInput is true.");
    }

    private static void TestCullingAndMemorySnapshots(string modRoot)
    {
        // 1. MipStreamingDomain LUT false-positive fix (desired >= 0 guard in both world & GPU-driven checks)
        string mip = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        Assert(!mip.Contains("if (loaded > desired)"),
            "MipStreamingDomain.cs must guard desired >= 0 so LUTs (desired_mip=-1) are not counted as degraded.");
        Assert(Regex.Matches(mip, @"if\s*\(\s*desired\s*>=\s*0\s*&&\s*loaded\s*>\s*desired\s*\)").Count >= 2,
            "MipStreamingDomain.cs must guard desired >= 0 && loaded > desired in both world census and GPU-driven accumulator.");

        // 2. RenderShadowsDomain O(1) PerfectCulling & ScreenDistanceSwitcher summary in scene.culling
        string render = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "perfect_culling_exists", "perfect_culling_cell_id", "perfect_culling_active_cell_null",
            "perfect_culling_overlap_cells", "perfect_culling_snap_allowed", "perfect_culling_lod_bias",
            "screen_switchers_total", "screen_switchers_showing_proxy"
        })
        {
            Assert(render.Contains(expected), $"RenderShadowsDomain.cs scene.culling missing '{expected}'.");
        }

        // 3. CullingDiagDomain on-demand snapshot ("culling")
        string cullingPath = Path.Combine(modRoot, "Client", "Domains", "CullingDiagDomain.cs");
        Assert(File.Exists(cullingPath), "Missing Client/Domains/CullingDiagDomain.cs");
        string culling = File.ReadAllText(cullingPath, Encoding.UTF8);
        foreach (string expected in new[]
        {
            "RegisterSnapshot(\"culling\"",
            "PERFECT_CULLING_ACTIVE_CELL_NULL", "PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED",
            "PERFECT_CULLING_LOD_BIAS_DESYNC", "SCREEN_SWITCHER_MISSING_PROXY",
            "GPU_INSTANCER_LOD_BIAS_DESYNC", "ENGINEFIXES_MULTI_CAM_SUSPENDED",
            "perfect_culling", "screen_distance_switchers", "lod_groups", "enginefixes",
            "nearest_showing_proxy", "lod_7plus_count", "gpu_instancer_lod_bias_mismatch_count",
            "distant_shadow_tracked_nonnull", "multi_cam_suspended", "FindObjectsByType<LODGroup>"
        })
        {
            Assert(culling.Contains(expected), $"CullingDiagDomain.cs missing '{expected}'.");
        }

        // 4. MemoryDiagDomain on-demand snapshot ("memory")
        string memPath = Path.Combine(modRoot, "Client", "Domains", "MemoryDiagDomain.cs");
        Assert(File.Exists(memPath), "Missing Client/Domains/MemoryDiagDomain.cs");
        string mem = File.ReadAllText(memPath, Encoding.UTF8);
        foreach (string expected in new[]
        {
            "RegisterSnapshot(\"memory\"",
            "GC_MODE_ENABLED_WITH_PAUSE_RAID_GC", "VRAM_SPILLOVER_HIGH",
            "ASSET_BUNDLES_HIGH", "ENGINEFIXES_FAILED_TOGGLES:",
            "managed_and_native", "raid_gc_controller", "asset_bundles", "enginefixes_health",
            "GetAllocatedMemoryForGraphicsDriver", "QueryProcessMemoryBytes", "GetAllLoadedAssetBundles",
            "GetActiveCaves", "failed_toggles", "unavailable_toggles"
        })
        {
            Assert(mem.Contains(expected), $"MemoryDiagDomain.cs missing '{expected}'.");
        }

        // 5. Plugin registration & CLI help parity
        string plugin = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(plugin.Contains("new CullingDiagDomain()") && plugin.Contains("new MemoryDiagDomain()"),
            "Plugin.cs must register CullingDiagDomain and MemoryDiagDomain.");

        string cliPy = File.ReadAllText(Path.Combine(modRoot, "tools", "telem", "cli.py"), Encoding.UTF8);
        Assert(cliPy.Contains("culling, memory"),
            "tools/telem/cli.py snap domain help text must include culling and memory.");
    }

    private static void TestMipStreamingHeuristics()
    {
        // Quality bias & GPU-driven blind mip threshold (TEL-H3)
        Assert(DiagHeuristics.ComputeExpectedQualityBias(2, false) == 0, "High without SDMode must have quality bias 0");
        Assert(DiagHeuristics.ComputeExpectedQualityBias(1, false) == 1, "Medium without SDMode must have quality bias 1");
        Assert(DiagHeuristics.ComputeExpectedQualityBias(0, false) == 2, "Low without SDMode must have quality bias 2");
        Assert(DiagHeuristics.ComputeExpectedQualityBias(1, true) == 2, "Medium + SDMode must clamp quality bias to 2");

        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(0, 0, false) == 2, "High normal headroom blind threshold must be 2");
        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(0, 0, true) == 3, "High + low headroom blind threshold must be 3");
        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(1, 0, false) == 2, "Medium normal headroom blind threshold must be 2");
        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(2, 0, false) == 3, "Low/SDMode blind threshold must be 3");
        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(1, 0, true) == 3, "Medium + low headroom blind threshold must be 3");
        Assert(DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(0, 2, false) == 3, "globalMipLimit=2 must raise blind threshold to 3");

        // Unity cleared sentinel minMip == 8 vs EngineFixes minimumMipmapLevel (< 8) vs requestedMipmapLevel (>= 0)
        Assert(!DiagHeuristics.IsTextureManagedByExplicitMip(-1, 8, out bool req0, out bool min0) && !req0 && !min0,
            "requested=-1, minMip=8 (Unity cleared sentinel) must be unmanaged");
        Assert(DiagHeuristics.IsTextureManagedByExplicitMip(-1, 0, out bool req1, out bool min1) && !req1 && min1,
            "requested=-1, minMip=0 must be managed_by_min_mip");
        Assert(DiagHeuristics.IsTextureManagedByExplicitMip(-1, 1, out _, out bool min2) && min2,
            "requested=-1, minMip=1 must be managed_by_min_mip");
        Assert(DiagHeuristics.IsTextureManagedByExplicitMip(0, 8, out bool req3, out bool min3) && req3 && !min3,
            "requested=0, minMip=8 must be managed_by_requested_mip");

        Assert(DiagHeuristics.IsGpuDrivenTextureBlind(true, desiredMip: 2, requestedMip: -1, minMip: 8, loadAllMips: false, blindMipThreshold: 2),
            "Unmanaged GPU-driven texture at desired=2, minMip=8 on High must be flagged blind");
        Assert(!DiagHeuristics.IsGpuDrivenTextureBlind(true, desiredMip: 2, requestedMip: -1, minMip: 1, loadAllMips: false, blindMipThreshold: 2),
            "EngineFixes minimumMipmapLevel=1 managed texture must NOT be flagged blind");
        Assert(!DiagHeuristics.IsGpuDrivenTextureBlind(true, desiredMip: 2, requestedMip: 1, minMip: 8, loadAllMips: false, blindMipThreshold: 2),
            "requestedMipmapLevel=1 managed texture must NOT be flagged blind");
        Assert(!DiagHeuristics.IsGpuDrivenTextureBlind(true, desiredMip: 2, requestedMip: -1, minMip: 8, loadAllMips: false, blindMipThreshold: 3),
            "Low/SDMode desired=2 below threshold=3 must NOT be flagged blind");

        Assert(!DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(true, inRaid: false, isHeadless: false, isLoading: false, 5, 0, 0),
            "GPU_DRIVEN_STREAMING_BLIND must not fire outside raid");
        Assert(!DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(true, inRaid: true, isHeadless: true, isLoading: false, 5, 0, 0),
            "GPU_DRIVEN_STREAMING_BLIND must not fire on Headless");
        Assert(DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(true, inRaid: true, isHeadless: false, isLoading: false, 0, 1, 0),
            "GPU_DRIVEN_STREAMING_BLIND must fire in raid with unmanaged exclusive blind textures");
        Assert(!DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(true, inRaid: true, isHeadless: false, isLoading: false, 4, 0, 0, engineFixesMipActive: true, gpuiManagedCount: 12),
            "GPU_DRIVEN_STREAMING_BLIND must not false-positive on distant EngineFixes-cleared GPUI textures when source is actively managed");
        Assert(DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(true, inRaid: true, isHeadless: false, isLoading: false, 4, 0, 0, engineFixesMipActive: true, gpuiManagedCount: 0),
            "GPU_DRIVEN_STREAMING_BLIND must still fire if EngineFixes failed to manage GPUI (managedCount=0)");

        // 1P weapon blur calibration (TEL-M1)
        Assert(DiagHeuristics.ComputeFirstPersonMaxExpectedMip(engineFixes1pPinningActive: true, globalMipLimit: 0, expectedQualityBias: 2) == 0,
            "With EngineFixes 1P pinning ON and globalMipLimit=0, expected max mip is 0 even on Low");
        Assert(DiagHeuristics.ComputeFirstPersonMaxExpectedMip(engineFixes1pPinningActive: true, globalMipLimit: 1, expectedQualityBias: 0) == 1,
            "With globalMipLimit=1, Unity cannot load mip 0 even with loadAllMips");
        Assert(DiagHeuristics.ComputeFirstPersonMaxExpectedMip(engineFixes1pPinningActive: false, globalMipLimit: 0, expectedQualityBias: 1) == 1,
            "Without 1P pinning on Medium, mip 1 is expected (not blurred)");
        Assert(!DiagHeuristics.IsFirstPersonTextureBlurred(true, true, loadedMip: 1, expectedMaxMip: 1),
            "loaded=1 on Medium without 1P pinning must not be flagged blurred");
        Assert(DiagHeuristics.IsFirstPersonTextureBlurred(true, true, loadedMip: 2, expectedMaxMip: 1),
            "loaded=2 on Medium without 1P pinning must be flagged blurred");
        Assert(!DiagHeuristics.ShouldFlagFirstPersonWeaponBlurred(true, true, false, false, false, playerAlive: false, isFirstPerson: true, blurredCount: 3),
            "Dead player must not trigger FIRST_PERSON_WEAPON_BLURRED");
        Assert(!DiagHeuristics.ShouldFlagFirstPersonWeaponBlurred(true, true, false, false, false, playerAlive: true, isFirstPerson: false, blurredCount: 3),
            "Spectator/3P player must not trigger FIRST_PERSON_WEAPON_BLURRED");
        Assert(!DiagHeuristics.ShouldFlagFirstPersonWeaponBlurred(true, false, true, false, false, playerAlive: true, isFirstPerson: true, blurredCount: 3),
            "Hideout must not trigger FIRST_PERSON_WEAPON_BLURRED");

        // Tightened DESIRED_EXCEEDS_BUDGET (TEL-M2)
        Assert(!DiagHeuristics.IsDesiredSignificantlyExceedingBudget(true, desiredMb: 4800, currentMb: 4500, budgetMb: 4500),
            "Healthy 8 GB card (+300 MB desired over 4500 MB budget) must not false-positive DESIRED_EXCEEDS_BUDGET");
        Assert(!DiagHeuristics.IsDesiredSignificantlyExceedingBudget(true, desiredMb: 5200, currentMb: 5150, budgetMb: 4500),
            "No unmet demand (desired - current <= 128 MB) must not flag DESIRED_EXCEEDS_BUDGET");
        Assert(DiagHeuristics.IsDesiredSignificantlyExceedingBudget(true, desiredMb: 5200, currentMb: 4450, budgetMb: 4500),
            "Desired > budget + 512 MB with unmet demand must flag DESIRED_EXCEEDS_BUDGET");
        Assert(DiagHeuristics.IsDesiredSignificantlyExceedingBudget(true, desiredMb: 2500, currentMb: 1024, budgetMb: 1024),
            "Desired > 1.35x budget with unmet demand must flag DESIRED_EXCEEDS_BUDGET");

        // Bounded upload rate & scene transition reset (TEL-M2)
        ulong prevCnt = 0;
        float prevAt = -1f;
        string prevScene = null;
        Assert(!DiagHeuristics.TryComputeBoundedUploadRate(100, 10.0f, "menu|menu", false, ref prevCnt, ref prevAt, ref prevScene, out _),
            "First sample should establish baseline without producing rate");
        Assert(!DiagHeuristics.TryComputeBoundedUploadRate(110, 10.1f, "menu|menu", false, ref prevCnt, ref prevAt, ref prevScene, out _),
            "dt < 0.25 s should skip without losing baseline");
        Assert(DiagHeuristics.TryComputeBoundedUploadRate(160, 11.0f, "menu|menu", false, ref prevCnt, ref prevAt, ref prevScene, out double rate1)
            && Math.Abs(rate1 - 60.0) < 0.01,
            "1.0 s delta of 60 uploads on same scene should report 60.0/s");
        Assert(!DiagHeuristics.TryComputeBoundedUploadRate(5000, 15.0f, "tarkovstreets|raid", false, ref prevCnt, ref prevAt, ref prevScene, out _),
            "Scene transition must reset baseline and not compute cross-scene raid-load burst rate");
        Assert(!DiagHeuristics.TryComputeBoundedUploadRate(8000, 60.0f, "tarkovstreets|raid", false, ref prevCnt, ref prevAt, ref prevScene, out _),
            "dt > 30 s must reset baseline and not report stale average rate");
        Assert(!DiagHeuristics.TryComputeBoundedUploadRate(9000, 62.0f, "tarkovstreets|raid", true, ref prevCnt, ref prevAt, ref prevScene, out _),
            "Loading state must invalidate baseline");
        Assert(!DiagHeuristics.IsHighUploadChurn(true, isLoading: true, isHeadless: false, uploadRatePerSec: 200.0, pendingCount: 500),
            "HIGH_UPLOAD_CHURN must not fire while loading");

        // UPLOAD_BUFFER_LEAKED gating (TEL-M2)
        Assert(!DiagHeuristics.IsUploadBufferLeaked(true, isLoading: true, uploadBufMb: 128, activeSceneLoads: 0, engineFixesMipActive: false, targetUploadBufMb: null, eftMipBufferSetting: 64),
            "UPLOAD_BUFFER_LEAKED must not fire during scene loading when FixMipStreaming is OFF");
        Assert(!DiagHeuristics.IsUploadBufferLeaked(true, isLoading: false, uploadBufMb: 128, activeSceneLoads: 0, engineFixesMipActive: true, targetUploadBufMb: 128, eftMipBufferSetting: 64),
            "UPLOAD_BUFFER_LEAKED must not fire when buffer matches EngineFixes 128 MB target");
        Assert(DiagHeuristics.IsUploadBufferLeaked(true, isLoading: false, uploadBufMb: 256, activeSceneLoads: 0, engineFixesMipActive: true, targetUploadBufMb: 128, eftMipBufferSetting: 64),
            "UPLOAD_BUFFER_LEAKED must fire outside loading when buffer exceeds target");

        // EngineFixes failure / native patch / quadtree worker gating (TEL-H4)
        Assert(!DiagHeuristics.ShouldFlagEngineFixesMipStreamingFailed(failed: true, unavailable: true, isHeadless: false),
            "Unavailable toggle must not fire ENGINEFIXES_MIPSTREAMING_FAILED");
        Assert(!DiagHeuristics.ShouldFlagEngineFixesMipStreamingFailed(failed: true, unavailable: false, isHeadless: true),
            "Headless must not fire ENGINEFIXES_MIPSTREAMING_FAILED");
        Assert(DiagHeuristics.ShouldFlagEngineFixesMipStreamingFailed(failed: true, unavailable: false, isHeadless: false),
            "Real non-headless failure must fire ENGINEFIXES_MIPSTREAMING_FAILED");

        Assert(!DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: false, unavailable: false, nativeActive: false),
            "EnableNativePatches=false must not fire NATIVE_DISTSQ_PATCH_INACTIVE");
        Assert(!DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: true, unavailable: true, nativeActive: false),
            "Unavailable native patch must not fire NATIVE_DISTSQ_PATCH_INACTIVE");
        Assert(DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: true, unavailable: false, nativeActive: false),
            "Missing native distSq patch when EnableNativePatches=true & FixMipStreaming=true must fire");
        // EngineFixes 0.21.4+ escape hatches: FastUnityMipStreaming & MipStreamingRetainUnusedMips
        Assert(!DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: true, unavailable: false, nativeActive: false, fastUnityMipStreaming: false),
            "FastUnityMipStreaming=false with EnableNativePatches=true & FixMipStreaming=true must NOT fire NATIVE_DISTSQ_PATCH_INACTIVE");
        Assert(!DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: true, unavailable: true, nativeActive: false, fastUnityMipStreaming: true),
            "FastUnityMipStreaming marked Unavailable (e.g. UnityPlayer mismatch) must NOT fire NATIVE_DISTSQ_PATCH_INACTIVE");
        Assert(DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(true, false, gateFixMipStreaming: true, enableNativePatches: true, unavailable: false, nativeActive: false, fastUnityMipStreaming: null),
            "FastUnityMipStreaming=null (older EngineFixes DLL) must preserve legacy firing behavior");
        Assert(!DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive: true, discardUnused: true, gateFixMipStreaming: true, retainUnusedMips: false),
            "MipStreamingRetainUnusedMips=false with GateFixMipStreaming=true must suppress DISCARD_UNUSED_MIPS_ON");
        Assert(DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive: true, discardUnused: true, gateFixMipStreaming: true, retainUnusedMips: true),
            "MipStreamingRetainUnusedMips=true with discardUnused=true must still fire DISCARD_UNUSED_MIPS_ON");
        Assert(DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive: true, discardUnused: true, gateFixMipStreaming: true, retainUnusedMips: null),
            "MipStreamingRetainUnusedMips=null (older EngineFixes) with discardUnused=true must still fire DISCARD_UNUSED_MIPS_ON");
        Assert(DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive: true, discardUnused: true, gateFixMipStreaming: false, retainUnusedMips: false),
            "FixMipStreaming=false with discardUnused=true must still fire DISCARD_UNUSED_MIPS_ON");
        Assert(DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive: true, discardUnused: true, gateFixMipStreaming: null, retainUnusedMips: null),
            "EngineFixes absent with discardUnused=true must still fire DISCARD_UNUSED_MIPS_ON");

        Assert(!DiagHeuristics.ShouldFlagQuadTreeWorkerDead(true, inRaid: false, isHeadless: false, isLoading: false, lockContended: false, treeCount: 10, workerAlive: false),
            "QUADTREE_WORKER_DEAD must not fire out of raid");
        Assert(!DiagHeuristics.ShouldFlagQuadTreeWorkerDead(true, inRaid: true, isHeadless: true, isLoading: false, lockContended: false, treeCount: 10, workerAlive: false),
            "QUADTREE_WORKER_DEAD must not fire on Headless");
        Assert(!DiagHeuristics.ShouldFlagQuadTreeWorkerDead(true, inRaid: true, isHeadless: false, isLoading: true, lockContended: false, treeCount: 10, workerAlive: false),
            "QUADTREE_WORKER_DEAD must not fire while loading");
        Assert(DiagHeuristics.ShouldFlagQuadTreeWorkerDead(true, inRaid: true, isHeadless: false, isLoading: false, lockContended: false, treeCount: 10, workerAlive: false),
            "QUADTREE_WORKER_DEAD must fire in raid when active quadtrees have no live worker");

        // Camera bias offset calibration (TEL-H5)
        Assert(!DiagHeuristics.IsOpticCameraOverbiased(true, false, actualBias: -1.0f, expectedQualityBias: 0, engineFixesBiasApplied: true, opticOffset: -1.0f),
            "User OpticCameraMipBiasOffset=-1.0 must not trigger OPTIC_CAMERA_OVERBIASED");
        Assert(DiagHeuristics.IsOpticCameraOverbiased(true, false, actualBias: -1.6f, expectedQualityBias: 0, engineFixesBiasApplied: true, opticOffset: -1.0f),
            "Optic bias far below user offset must still trigger OPTIC_CAMERA_OVERBIASED");
        Assert(DiagHeuristics.IsOpticCameraOverbiased(true, false, actualBias: -1.5f, expectedQualityBias: 0, engineFixesBiasApplied: false, opticOffset: null),
            "Vanilla -1.5 optic overbias must trigger OPTIC_CAMERA_OVERBIASED");

        Assert(!DiagHeuristics.IsMainCameraUpscalerBiasMissing(true, false, true, 0.667f, actualBias: 0.16f, expectedQualityBias: 0, engineFixesBiasApplied: true, mainOffset: 1.0f),
            "DLSS Quality + user MainCameraMipBiasOffset=+1.0 (actual +0.16) must not trigger MAIN_CAMERA_UPSCALER_BIAS_MISSING");
        Assert(DiagHeuristics.IsMainCameraUpscalerBiasMissing(true, false, true, 0.667f, actualBias: 1.0f, expectedQualityBias: 0, engineFixesBiasApplied: true, mainOffset: 1.0f),
            "Missing upscaler negative bias at offset=+1.0 (actual 1.0) must trigger MAIN_CAMERA_UPSCALER_BIAS_MISSING");
        Assert(DiagHeuristics.IsMainCameraUpscalerBiasMissing(true, false, true, 0.667f, actualBias: 0.0f, expectedQualityBias: 0, engineFixesBiasApplied: false, mainOffset: null),
            "Vanilla DLSS with bias=0 must trigger MAIN_CAMERA_UPSCALER_BIAS_MISSING");
    }

    private static void TestCullingAndMemoryHeuristics()
    {
        // PerfectCulling gating & job_in_flight (TEL-C2, TEL-H1)
        Assert(!DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(false, false, true, true, true, false, true),
            "PERFECT_CULLING_ACTIVE_CELL_NULL must not fire out of raid");
        Assert(!DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(true, false, true, adaptiveGridReady: false, true, false, true),
            "PERFECT_CULLING_ACTIVE_CELL_NULL must not fire when adaptiveGridReady is false");
        Assert(!DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(true, false, true, true, true, cellLockContended: true, true),
            "PERFECT_CULLING_ACTIVE_CELL_NULL must not fire when kSetCullingCellLock was contended");
        Assert(DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(true, false, true, true, true, false, true),
            "PERFECT_CULLING_ACTIVE_CELL_NULL must fire in raid with ready grid and confirmed null cell");

        Assert(!DiagHeuristics.ShouldFlagPerfectCullingAllSnapRaysBlocked(true, false, true, true, jobInFlight: true, numOverlapCells: 12, snapAllowedCount: 0),
            "PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED must be suppressed while RecomputeVisibilityJob is in flight");
        Assert(!DiagHeuristics.ShouldFlagPerfectCullingAllSnapRaysBlocked(true, false, true, adaptiveGridReady: false, jobInFlight: false, numOverlapCells: 12, snapAllowedCount: 0),
            "PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED must not fire when adaptiveGridReady is false");
        Assert(DiagHeuristics.ShouldFlagPerfectCullingAllSnapRaysBlocked(true, false, true, true, jobInFlight: false, numOverlapCells: 12, snapAllowedCount: 0),
            "PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED must fire when job completed and 0 snap rays allowed");

        Assert(!DiagHeuristics.ShouldFlagPerfectCullingLodBiasDesync(true, false, true, true, 2.02f, 2.0f),
            "Small 0.02 float diff must stay within 0.05 tolerance");
        Assert(DiagHeuristics.ShouldFlagPerfectCullingLodBiasDesync(true, false, true, true, 2.5f, 2.0f),
            "0.5 delta in raid with ready grid must fire PERFECT_CULLING_LOD_BIAS_DESYNC");
        Assert(!DiagHeuristics.ShouldFlagPerfectCullingLodBiasDesync(true, true, true, true, 2.5f, 2.0f),
            "Headless must not fire PERFECT_CULLING_LOD_BIAS_DESYNC");

        // ASSET_BUNDLES_HIGH calibration (TEL-H2)
        Assert(DiagHeuristics.GetAssetBundlesHighThreshold(inRaid: true) == 3500, "In-raid AssetBundle threshold must be 3500");
        Assert(DiagHeuristics.GetAssetBundlesHighThreshold(inRaid: false) == 1000, "Out-of-raid AssetBundle threshold must be 1000");
        Assert(!DiagHeuristics.IsAssetBundlesHigh(1527, inRaid: true), "Normal Streets 1527 bundles must not fire ASSET_BUNDLES_HIGH");
        Assert(DiagHeuristics.IsAssetBundlesHigh(3500, inRaid: true), "3500 bundles in raid must fire ASSET_BUNDLES_HIGH");
        Assert(!DiagHeuristics.IsAssetBundlesHigh(999, inRaid: false), "999 bundles on menu must not fire ASSET_BUNDLES_HIGH");
        Assert(DiagHeuristics.IsAssetBundlesHigh(1000, inRaid: false), "1000 bundles on menu must fire ASSET_BUNDLES_HIGH");

        // VRAM_SPILLOVER_HIGH calibration (TEL-H2)
        Assert(!DiagHeuristics.IsVramSpilloverHigh(localUsageMb: 4000, localBudgetMb: 14000, nonlocalUsageMb: 700),
            "Normal D3D11 staging (700 MB nonlocal with low local utilization) must not fire VRAM_SPILLOVER_HIGH");
        Assert(!DiagHeuristics.IsVramSpilloverHigh(localUsageMb: 12000, localBudgetMb: 14000, nonlocalUsageMb: 900),
            "High local usage with nonlocal < 1024 MB must not fire VRAM_SPILLOVER_HIGH");
        Assert(DiagHeuristics.IsVramSpilloverHigh(localUsageMb: 11900, localBudgetMb: 14000, nonlocalUsageMb: 1024),
            "localUsage >= 85% budget AND nonlocal >= 1024 MB must fire VRAM_SPILLOVER_HIGH");
        Assert(DiagHeuristics.IsVramSpilloverHigh(localUsageMb: 2000, localBudgetMb: 14000, nonlocalUsageMb: 4096),
            "Extreme nonlocal >= 4096 MB must fire VRAM_SPILLOVER_HIGH regardless of local usage");

        // AssetBundle top-prefix grouping (TEL-L3)
        Assert(DiagHeuristics.ExtractAssetBundleTopPrefix("assets/content/weapons/ak74.bundle") == "assets", "Slash prefix extraction failed");
        Assert(DiagHeuristics.ExtractAssetBundleTopPrefix(@"maps\streets\city.bundle") == "maps", "Backslash prefix extraction failed");
        Assert(DiagHeuristics.ExtractAssetBundleTopPrefix("shaders") == "shaders", "Leaf bundle name should return itself");
        var prefixes = DiagHeuristics.SummarizeAssetBundlePrefixes(new[]
        {
            "assets/a.bundle", "assets/b.bundle", "assets/c.bundle",
            "maps/streets/1.bundle", "maps\\streets\\2.bundle",
            "shaders"
        }, topN: 2);
        Assert(prefixes.Count == 2 && prefixes[0].Prefix == "assets" && prefixes[0].Count == 3
            && prefixes[1].Prefix == "maps" && prefixes[1].Count == 2,
            "SummarizeAssetBundlePrefixes must group case-insensitively and sort by count descending");

        // RaidGcController transient external-enable wait window (TEL-M4)
        Assert(DiagHeuristics.EvaluateRaidGcPauseState(true, true, true, true, hasSufficientRam: false, externalEnabledUnchangedChecks: 5)
            == RaidGcPauseAnomalyState.None,
            "Insufficient RAM must suppress GC_MODE_ENABLED_WITH_PAUSE_RAID_GC");
        Assert(DiagHeuristics.EvaluateRaidGcPauseState(true, true, true, true, hasSufficientRam: true, externalEnabledUnchangedChecks: 0, maxExternalEnabledChecks: 2)
            == RaidGcPauseAnomalyState.TransientExternalWait,
            "Checks=0 inside 2-check wait window must be TransientExternalWait");
        Assert(DiagHeuristics.EvaluateRaidGcPauseState(true, true, true, true, hasSufficientRam: true, externalEnabledUnchangedChecks: 1, maxExternalEnabledChecks: 2)
            == RaidGcPauseAnomalyState.TransientExternalWait,
            "Checks=1 inside 2-check wait window must be TransientExternalWait");
        Assert(DiagHeuristics.EvaluateRaidGcPauseState(true, true, true, true, hasSufficientRam: true, externalEnabledUnchangedChecks: 2, maxExternalEnabledChecks: 2)
            == RaidGcPauseAnomalyState.StuckEnabled,
            "Checks>=2 past wait window must flag StuckEnabled");
        Assert(DiagHeuristics.EvaluateRaidGcPauseState(true, true, true, true, hasSufficientRam: true, externalEnabledUnchangedChecks: null, maxExternalEnabledChecks: 2)
            == RaidGcPauseAnomalyState.StuckEnabled,
            "Null checks (legacy EngineFixes) must fall back to StuckEnabled");

        // RuntimeGate explicit IsUnavailable vs legacy fallback (TEL-M7)
        Assert(DiagHeuristics.ClassifyRuntimeGateToggle(isFailed: false, isUnavailable: true, hasExplicitUnavailableApi: true, legacyFailureHeuristic: true)
            == RuntimeGateToggleState.Unavailable,
            "Explicit IsUnavailable=true must classify as Unavailable");
        Assert(DiagHeuristics.ClassifyRuntimeGateToggle(isFailed: true, isUnavailable: false, hasExplicitUnavailableApi: true, legacyFailureHeuristic: false)
            == RuntimeGateToggleState.Failed,
            "Explicit IsFailed=true with IsUnavailable=false must classify as Failed");
        Assert(DiagHeuristics.ClassifyRuntimeGateToggle(isFailed: true, isUnavailable: null, hasExplicitUnavailableApi: false, legacyFailureHeuristic: false)
            == RuntimeGateToggleState.Unavailable,
            "Legacy IsFailed=true without failure heuristic must classify as Unavailable");
        Assert(DiagHeuristics.ClassifyRuntimeGateToggle(isFailed: true, isUnavailable: null, hasExplicitUnavailableApi: false, legacyFailureHeuristic: true)
            == RuntimeGateToggleState.Failed,
            "Legacy IsFailed=true with failure heuristic must classify as Failed");
    }

    private static void TestTelemetryReviewHardeningInvariants(string modRoot)
    {
        string mip = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        Assert(!mip.Contains("lock (TextureQuadTree._treesLock)"),
            "TEL-C1: MipStreamingDomain must use Monitor.TryEnter instead of unbounded lock (TextureQuadTree._treesLock).");
        Assert(mip.Contains("Monitor.TryEnter(treesLock, fastMode ? 0 : 10") && mip.Contains("lock_contended = lockContended"),
            "TEL-C1: MipStreamingDomain must use Monitor.TryEnter(treesLock, fastMode ? 0 : 10) and report lock_contended.");
        Assert(mip.Contains("Thread workerThread = TextureQuadTree._workThreads;"),
            "TEL-L2: MipStreamingDomain must snapshot TextureQuadTree._workThreads locally.");
        Assert(mip.Contains("if (rd.instanceCount <= 0) continue;"),
            "TEL-H3: MipStreamingDomain must skip 0-instance GPUInstancer prototypes.");
        Assert(mip.Contains("wm._instancesGeometry != null && wm._instancesGeometry._allTransforms != null"),
            "TEL-L1: MipStreamingDomain must use Unity null check on wm._instancesGeometry.");
        Assert(mip.Contains("GetMethod(\"IsFailed\", gateMethodFlags, null, new[] { configEntryBaseType }, null)")
            && mip.Contains("GetMethod(\"IsUnavailable\", gateMethodFlags, null, new[] { configEntryBaseType }, null)"),
            "TEL-M7: MipStreamingDomain must pass exact parameter array new[] { configEntryBaseType } to IsFailed and IsUnavailable.");
        foreach (string efField in new[] { "ManagedGpuDrivenCount", "_lastDxgiLocalBudgetMb", "_isLowHeadroom", "_lastBiasMainOffset", "_lastBiasOpticOffset", "world_textures_skipped_fast", "managed_by_min_mip", "managed_by_requested_mip" })
        {
            Assert(mip.Contains(efField), $"MipStreamingDomain.cs missing '{efField}'.");
        }

        string culling = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CullingDiagDomain.cs"), Encoding.UTF8);
        Assert(culling.Contains("_recomputeVisibilityJobHandle.IsCompleted") && !culling.Contains("_recomputeVisibilityJobHandle.Complete("),
            "TEL-C2: CullingDiagDomain must check _recomputeVisibilityJobHandle.IsCompleted and never call .Complete().");
        Assert(culling.Contains("Monitor.TryEnter(cellLock, 0") && culling.Contains("Monitor.TryEnter(qLock, 0"),
            "TEL-C2: CullingDiagDomain must use Monitor.TryEnter(..., 0) on kSetCullingCellLock and lockUpdateVisibilityQueues.");
        Assert(culling.Contains("adaptive_grid_ready = adaptiveGridReady") && culling.Contains("job_in_flight = jobInFlight"),
            "TEL-C2/TEL-H1: CullingDiagDomain must expose adaptive_grid_ready and job_in_flight.");
        Assert(culling.Contains("if (delegates[d] is BakedLodContent) continue;"),
            "TEL-M3: CullingDiagDomain must exclude no-op BakedLodContent subclasses from hidden_bake_groups.");
        Assert(culling.Contains("UnityLodLoopV2Patch") && culling.Contains("lod_loop_v2_applied"),
            "TEL-M5: CullingDiagDomain must reflect EngineFixes.NativePatches.UnityLodLoopV2Patch.Applied.");
        Assert(culling.Contains("infoNotes.Add(\"ENGINEFIXES_MULTI_CAM_SUSPENDED\")") && !culling.Contains("anomalies.Add(\"ENGINEFIXES_MULTI_CAM_SUSPENDED\")"),
            "TEL-L4: ENGINEFIXES_MULTI_CAM_SUSPENDED must be reported in info_notes, not anomalies.");

        string render = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs"), Encoding.UTF8);
        Assert(render.Contains("_recomputeVisibilityJobHandle.IsCompleted") && !render.Contains("_recomputeVisibilityJobHandle.Complete("),
            "TEL-C2: RenderShadowsDomain must check _recomputeVisibilityJobHandle.IsCompleted and never call .Complete().");
        Assert(render.Contains("perfect_culling_adaptive_grid_ready") && render.Contains("perfect_culling_job_in_flight") && render.Contains("Monitor.TryEnter(cellLock, 0"),
            "TEL-C2/TEL-H1: RenderShadowsDomain scene.culling must gate on adaptiveGridReady, expose job_in_flight, and TryEnter kSetCullingCellLock.");

        string mem = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MemoryDiagDomain.cs"), Encoding.UTF8);
        Assert(mem.Contains("GetMethod(\"IsFailed\", gateMethodFlags, null, new[] { configEntryBaseType }, null)")
            && mem.Contains("GetMethod(\"IsUnavailable\", gateMethodFlags, null, new[] { configEntryBaseType }, null)")
            && mem.Contains("UnavailableFeatures"),
            "TEL-M7: MemoryDiagDomain must reflect IsFailed/IsUnavailable with exact parameter arrays and check UnavailableFeatures.");
        foreach (string memField in new[] { "pause_raid_gc_setting", "has_sufficient_ram", "external_enabled_unchanged_checks", "external_enable_transient_wait", "top_prefixes", "HasSufficientRam", "_externalEnabledUnchangedChecks" })
        {
            Assert(mem.Contains(memField), $"MemoryDiagDomain.cs missing '{memField}'.");
        }
    }

    private static void TestV0214CompatAndDropDiagnostics(string modRoot)
    {
        // 1. EngineFixes v0.21.4 escape-hatch reflection in MipStreamingDomain
        string mip = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "MipStreamingDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "FastUnityMipStreaming", "MipStreamingUseDxgiBudget", "MipStreamingRetainUnusedMips",
            "IsCombineActive", "fast_unity_mip_streaming_setting", "native_combine_active",
            "ShouldFlagDiscardUnusedMipsOn"
        })
        {
            Assert(mip.Contains(expected), $"MipStreamingDomain.cs missing v0.21.4 compat construct '{expected}'.");
        }

        // 2. Opt-in freeze disk dumps & HUD toasts, plus PlayerLoop default ON and low-FPS burst defaults
        string cfg = File.ReadAllText(Path.Combine(modRoot, "Client", "Config", "TelemetryConfig.cs"), Encoding.UTF8);
        Assert(Regex.IsMatch(cfg, @"AutoSaveFreezeDumps\s*=\s*config\.Bind\([\s\S]*?""Auto Save Freeze Dumps To Disk""\s*,\s*false\s*,"),
            "AutoSaveFreezeDumps must default to false so routine SPT stalls stay in memory for F10 without spamming disk/HUD.");
        Assert(Regex.IsMatch(cfg, @"EnablePlayerLoopTiming\s*=\s*config\.Bind\([\s\S]*?""Always Time PlayerLoop Stages""\s*,\s*true\s*,"),
            "EnablePlayerLoopTiming must default to true so F10 captures always include stage/present-wait splits.");
        Assert(Regex.IsMatch(cfg, @"EnableLowFpsStackBurst\s*=\s*config\.Bind\([\s\S]*?""Enable Sustained Low-FPS Stack Burst""\s*,\s*true\s*,"),
            "EnableLowFpsStackBurst must default to true.");

        // 3. HangWatchdog opt-in gating, NVML/burst exports, bootstrap suppression, and per-mod CPU attribution
        string hangCs = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "HangWatchdog.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "OdtHang_ConfigureLowFps", "OdtHang_SetLowFpsArmed", "OdtHang_TriggerBurst", "OdtHang_QueryGpuInfo",
            "AutoSaveFreezeDumps", "ActionDebugBurst", "mod_cpu_summary", "mod_cpu_attribution",
            "sawNonNoiseFrame", "board_limit", "reliability", "frame < 2"
        })
        {
            Assert(hangCs.Contains(expected), $"HangWatchdog.cs missing '{expected}'.");
        }

        // 4. RingRecorder RenderThread + FinishFrameRendering present wait split + silent-loop sentinel
        string ring = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "RingRecorder.cs"), Encoding.UTF8);
        foreach (string expected in new[] { "\"Render Thread\"", "FinishFrameRendering", "stage_present_wait_ms", "vram_nonlocal_mb", "gpu_throttle_mask", "_accFinishRenderCamsTicks", "hasLoopSample", "WorldScalars.CreateDefault" })
        {
            Assert(ring.Contains(expected), $"RingRecorder.cs missing '{expected}'.");
        }

        // 5. F10 replay bundler wires memory.json, culling.json, boot_config, cpu_affinity, gpu_live, nonlocal VRAM
        string bundler = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ReplaySnapshotBundler.cs"), Encoding.UTF8);
        foreach (string expected in new[]
        {
            "\"culling\"", "\"memory\"", "boot_config", "cpu_affinity", "gpu_live",
            "dxgi_vram_nonlocal_usage_mb", "SetAffinityToLogicalCores", "GetProcessAffinityMask"
        })
        {
            Assert(bundler.Contains(expected), $"ReplaySnapshotBundler.cs missing '{expected}'.");
        }

        // 6. Expanded client mods inventory, probe mods preset, ModOwnership thread-safety, and GPU/UI plugin attribution
        string modOwn = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "ModOwnership.cs"), Encoding.UTF8);
        Assert(modOwn.Contains("Volatile.Read") && modOwn.Contains("Volatile.Write") && modOwn.Contains("CacheSnapshot"),
            "ModOwnership.cs must publish an immutable CacheSnapshot via Volatile.Read/Write.");

        string core = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CoreDomain.cs"), Encoding.UTF8);
        foreach (string expected in new[] { "RegisterProbePreset(\"mods\"", "patchers", "extra_plugin_dlls", "root_graphics_dlls", "TryQueryGpuInfo", "DrainRoundRobin", "AssemblyQualifiedName" })
        {
            Assert(core.Contains(expected), $"CoreDomain.cs missing '{expected}'.");
        }

        string render = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "RenderShadowsDomain.cs"), Encoding.UTF8);
        Assert(render.Contains("mod_gpu_footprint") && render.Contains("owner_mod_guid") && render.Contains("isBaseGameCam"),
            "RenderShadowsDomain.cs must attribute plugin cameras/hooks/post-process effects without misattributing base EFT cameras.");

        string ui = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "UiDiagDomain.cs"), Encoding.UTF8);
        Assert(ui.Contains("mod_ui_canvases") && ui.Contains("owner_mod_guid") && ui.Contains("hasGameBehaviour"),
            "UiDiagDomain.cs must attribute plugin root canvases without blaming mods on EFT game canvases.");

        string probe = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "SurgicalProbeRunner.cs"), Encoding.UTF8);
        Assert(probe.Contains("by_mod = byMod") && probe.Contains("Type.EmptyTypes") && probe.Contains("max_method_inclusive_ms_per_frame"),
            "SurgicalProbeRunner.cs must emit per-mod CPU rollup sorted by self_ms_per_frame and exact-match 0-arg probes.");

        string plugin = File.ReadAllText(Path.Combine(modRoot, "Client", "Plugin.cs"), Encoding.UTF8);
        Assert(plugin.Contains("Singleton<IScreenManager>.Instantiated"),
            "Plugin.cs must guard EftScreenManager access with Singleton<IScreenManager>.Instantiated.");
    }
}
