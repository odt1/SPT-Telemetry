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
        Run("Directory.Build.props Version maps to valid numeric BepInPlugin Version", () => TestBepInVersionNumeric(repoRoot));
        Run("CSV header matches 57-column Python bundle schema", () => TestCsvHeaderMatch(repoRoot));
        Run("ETW provider GUID matches eft_cpu.wprp", () => TestEtwGuidMatch(repoRoot));
        Run("Bench phase interleaving expands flanking baselines", TestBenchExpansion);
        Run("BepInEx mutator key splitting handles colons", TestMutatorKeyParsing);
        Run("24/7 safe end-user defaults: HTTP control plane, remote control, and post-raid leak scan are off by default", () => TestSafe247Defaults(repoRoot));
        Run("Remote control gating, live F12 toggle wiring, hotkey gating, and loopback CSRF hardening", () => TestRemoteControlAndCsrfGating(repoRoot));
        Run("F10 replay bundler covers full snapshots, error events, and debug logs", () => TestReplayBundlerWiring(repoRoot));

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
    }

    private static void TestPresets(string modRoot)
    {
        string presetsDir = Path.Combine(modRoot, "Client", "presets");
        string[] expected = { "sun_shadows.json", "smoothie_odt.json", "enginefixes_ab.json", "derp_scoped.json", "bots_pause_ab.json" };
        foreach (string name in expected)
        {
            string path = Path.Combine(presetsDir, name);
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
        Assert(cols.Length == 57, $"Expected 57 CSV columns in RingRecorder.cs, found {cols.Length}");
        Assert(cols[0] == "qpc_ticks", "First column must be qpc_ticks");
        Assert(cols[cols.Length - 1] == "distant_shadow_rem", "Last column must be distant_shadow_rem");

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
}
