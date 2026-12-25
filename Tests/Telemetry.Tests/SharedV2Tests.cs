using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using DiagHeuristics = OdtTelemetry.Shared.Analysis.DiagHeuristics;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Tests;

internal static class SharedV2Tests
{
    public static void RunAll(string modRoot, Action<string, Action> run, Action<bool, string> assert)
    {
        run("Shared v2: Client TelemetryJson <-> Host System.Text.Json SnakeCaseLower wire round-trip & edge cases", () => TestWireRoundTrip(assert));
        run("Shared v2: DiagHeuristics (pools, rolling mip ring, dup RTs, physics, ragdolls, coroutine kill, subsystems)", () => TestV2Heuristics(assert));
        run("Shared v2: SignalAnalyzer (203ms wave vs noise, 2s step change, high-FPS micro-stutters, covariate diff)", () => TestSignalAnalyzer(assert));
        run("Shared v2: KnownIssuesEngine (HollywoodFX+RagdollKinetics, SPTVRAMCleaner+RaidMenuCleanupFix exempt, low-core affinity, COROUTINE_KILLED)", () => TestKnownIssuesEngine(assert));
        run("Shared v2: SummaryMarkdownRenderer and ReportHtmlRenderer self-contained XSS-safe rendering", () => TestRenderers(assert));
        run("Shared v2: PrivacyScrubber canary test across ALL artifact types (Windows + Linux/Wine + REPORT.html + crash_raw.json)", () => TestPrivacyCanaryAllArtifacts(assert));
        run("Shared v2: Client/Preloader/Native/GpuProbe/LiveInspector v2 invariants", () => TestV2ArchitectureInvariants(modRoot, assert));
        run("Shared v3: NativeProbeSpecParser targets, reg/deref1/deref2/retaddr, hex bytes, and pointer chains", () => TestNativeProbeSpecParser(assert));
        run("Shared v2: NativeAOT telem.exe end-to-end golden-zip CLI verification", () => TestNativeAotGoldenZip(modRoot, assert));
    }

    private static void TestWireRoundTrip(Action<bool, string> assert)
    {
        var original = new BundleSummary
        {
            SchemaVersion = TelemetrySchema.CurrentVersion,
            SourceKind = "replay",
            System = new SystemSummaryDto
            {
                CaptureId = "20261213-060000_Lighthouse_replay",
                CapturedUtc = "2026-12-13T06:00:00Z",
                Map = "Lighthouse",
                InRaid = true,
                Cpu = "Ryzen 7 9800X3D",
                CpuLogicalCores = 16,
                ActiveLogicalCores = 8,
                ProcessAffinityMask = "0x5555",
                OnlyPhysicalCoresSetting = true,
                AutoEmptyWorkingSet = true,
                Gpu = "RTX 4080 SUPER",
                GpuVramMb = 16045,
                SystemRamMb = 65110,
                ClientModsCount = 171,
                ServerModsCount = 26,
                NativeHooks = new List<string> { "dxgi.dll (ReShade 6.3)" },
                EngineFixesBanner = "EngineFixes 0.30.0 (healthy)",
                EngineFixesDisabledAll = false
            },
            Memory = new MemorySummaryDto
            {
                ProcessPrivateMb = 34915.4,
                MonoUsedMb = 4006.7,
                DxgiLocalMb = 5931.6,
                DxgiBudgetMb = 15209.0,
                DxgiNonlocalMb = 412.5,
                GcMode = "Disabled",
                AssetBundlesLoaded = 2209,
                ObjectsFactoryPoolsTotal = 412,
                ObjectsFactoryStaleCrossRaid = 0,
                ObjectsFactoryZombies = 0,
                MipUploadRate10s = 12.4,
                MipDormantNonstreamMb = 640.0
            },
            Findings = new List<Finding>
            {
                new()
                {
                    Id = "COROUTINE_KILLED_TEST",
                    Severity = FindingSeverity.High,
                    Category = "crash",
                    Domain = "errors",
                    Title = "Test coroutine death",
                    Detail = "Stopped cleanly"
                }
            },
            Crash = new CrashRawRecord
            {
                Pid = 44716,
                Tid = 1234,
                ExceptionCodeHex = "0xC0000005",
                ExceptionName = "EXCEPTION_ACCESS_VIOLATION",
                FaultAddressHex = "0x0000000000000003",
                Phase = "raid_unloading",
                ActivePlugin = "com.odt.enginefixes",
                WineProton = "Wine 9.0 / Proton Experimental"
            },
            GpuProbe = new GpuProbeResultDto
            {
                DurationSec = 5.0,
                FramesSampled = 600,
                TotalGpuP50Ms = 8.42,
                Passes = new List<GpuPassTimingDto>
                {
                    new()
                    {
                        Camera = "FPS Camera",
                        Stage = "AfterGBuffer",
                        PassName = "FTFX_XeGTAO_Main",
                        MainCpuP50Ms = 0.05,
                        RtCpuP50Ms = 0.08,
                        GpuP50Ms = 0.62,
                        GpuP95Ms = 0.68,
                        Dispatches = 3,
                        BufferUploadKb = 12.0,
                        UavHazards = 1
                    }
                }
            }
        };

        // Serialize via Client serializer (System.Text.Json SnakeCaseLower via TelemetryJson)
        string clientJson = TelemetryJson.SerializeSnake(original);
        assert(clientJson.Contains("\"process_affinity_mask\":\"0x5555\""), "Expected snake_case process_affinity_mask");
        assert(clientJson.Contains("\"dxgi_nonlocal_mb\":412.5"), "Expected snake_case dxgi_nonlocal_mb");
        assert(clientJson.Contains("\"gc_mode\":\"Disabled\""), "Expected snake_case gc_mode");
        assert(clientJson.Contains("\"buffer_upload_kb\":12"), "Expected snake_case buffer_upload_kb");

        // Verify TelemetryJson preserves literal '+' / '<' / '>' (no \u002B / \u003C escaping), NaN, cycles, and tolerant coercion
        string relaxed = TelemetryJson.Serialize(new { sym = "GameAssembly.dll+0x1234", tag = "<PLAYER>", nanVal = float.NaN });
        assert(relaxed.Contains("\"GameAssembly.dll+0x1234\""), "Expected unescaped '+' in TelemetryJson output");
        assert(relaxed.Contains("\"<PLAYER>\""), "Expected unescaped '<PLAYER>' in TelemetryJson output");
        assert(relaxed.Contains("\"NaN\""), "Expected AllowNamedFloatingPointLiterals for float.NaN");

        var cyc = new Dictionary<string, object> { ["name"] = "loop" };
        cyc["self"] = cyc;
        string cycJson = TelemetryJson.Serialize(cyc);
        assert(cycJson.Contains("\"self\":null"), $"Expected ReferenceHandler.IgnoreCycles to serialize self-reference as null, got: {cycJson}");

        var inMem = new JsonObject(TelemetryJson.NodeOptions) { ["IntVal"] = 42, ["StrFloat"] = "3.5", ["Flag"] = "1" };
        assert(Math.Abs((inMem.GetDouble("intval") ?? 0) - 42.0) < 0.001, "Expected case-insensitive int -> double coercion on in-memory JsonObject");
        assert(Math.Abs((inMem.GetFloat("strfloat") ?? 0f) - 3.5f) < 0.001f, "Expected string -> float coercion");
        assert(inMem.GetBool("flag") == true, "Expected '1' -> true coercion");
        var bcl = TelemetryJson.UnwrapToBcl(TelemetryJson.ParseObject("{\"a\":123,\"b\":[true,\"x\"]}"));
        assert(bcl is Dictionary<string, object> d && d["a"] is long l && l == 123L, "Expected UnwrapToBcl to produce plain BCL Dictionary/long");

        // Deserialize via Host AOT serializer (System.Text.Json source-gen SnakeCaseLower)
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize(clientJson, TelemetryJsonContext.Default.BundleSummary);
        assert(roundTripped != null, "STJ AOT deserialize returned null");
        assert(roundTripped.System.ProcessAffinityMask == "0x5555", "ProcessAffinityMask mismatch across wire");
        assert(roundTripped.System.ActiveLogicalCores == 8, "ActiveLogicalCores mismatch across wire");
        assert(roundTripped.Memory.GcMode == "Disabled", "GcMode mismatch across wire");
        assert(Math.Abs((roundTripped.Memory.DxgiNonlocalMb ?? 0) - 412.5) < 0.01, "DxgiNonlocalMb mismatch");
        assert(roundTripped.Crash != null && roundTripped.Crash.WineProton.Contains("Proton"), "Crash record mismatch");
        assert(roundTripped.GpuProbe != null && roundTripped.GpuProbe.Passes.Count == 1 && roundTripped.GpuProbe.Passes[0].UavHazards == 1, "GpuProbe record mismatch");
    }

    private static void TestV2Heuristics(Action<bool, string> assert)
    {
        // ObjectsFactory
        assert(DiagHeuristics.IsObjectsFactoryZombiePoolsPresent(1, isLoading: false), "Zombie pool should flag");
        assert(!DiagHeuristics.IsObjectsFactoryZombiePoolsPresent(1, isLoading: true), "Loading should suppress zombie pool flag");
        assert(DiagHeuristics.IsObjectsFactoryStaleCrossRaidHigh(true, 2, 150), "Raid 2 >=150 stale should flag");
        assert(!DiagHeuristics.IsObjectsFactoryStaleCrossRaidHigh(true, 1, 200), "Raid 1 should not flag cross-raid stale");
        assert(DiagHeuristics.IsPlayerZombiePoolLeaked(false, false, true), "Out of raid player zombie pool should flag");

        // Rolling mip upload ring
        var ring = new List<MipUploadRingSample>();
        for (int i = 0; i < 25; i++)
        {
            ring.Add(new MipUploadRingSample
            {
                RealtimeSec = 100f + i * 0.5f,
                UploadCount = 1000UL + (ulong)(i * 35), // 70 uploads/sec
                SceneKey = "Lighthouse",
                IsLoading = false
            });
        }
        assert(DiagHeuristics.TryComputeRollingUploadRate(ring, 112f, "Lighthouse", 10.0, out double rate10, out ulong delta10), "Rolling 10s rate should compute");
        assert(Math.Abs(rate10 - 70.0) < 0.1 && delta10 == 700, $"Expected 70/s (delta 700), got {rate10:F2}/s (delta {delta10})");
        assert(DiagHeuristics.IsHighUploadChurn(true, false, false, rate10, 0), "70/s should trigger HIGH_UPLOAD_CHURN");

        // Duplicate RenderTextures
        var rts = new List<(string, int, int, bool, long)>
        {
            ("DLSSWrapper_Output", 2560, 1440, true, 30L * 1024 * 1024),
            ("DLSSWrapper_Output", 2560, 1440, true, 30L * 1024 * 1024),
            ("DLSSWrapper_Output", 2560, 1440, true, 30L * 1024 * 1024),
            ("ShadowMap", 4096, 4096, true, 64L * 1024 * 1024),
            ("ShadowMap", 4096, 4096, true, 64L * 1024 * 1024),
            ("ShadowMap", 4096, 4096, true, 64L * 1024 * 1024),
            ("UncreatedRT", 2560, 1440, false, 40L * 1024 * 1024)
        };
        var dups = DiagHeuristics.DetectDuplicateRenderTextures(rts);
        assert(dups.Count == 1 && dups[0].Name == "DLSSWrapper_Output" && dups[0].Count == 3, "Duplicate RT detection failed");

        // Physics & Ragdoll & Coroutine & Subsystems
        assert(DiagHeuristics.IsPhysicsSimulateIdleLeak(true, true, 2, 0), "Idle physics leak should flag");
        assert(!DiagHeuristics.IsPhysicsSimulateIdleLeak(true, true, 2, 1), "Active ragdoll should not flag idle physics leak");
        assert(DiagHeuristics.IsPooledPrefabLivePhysics(-9999f, null), "UNSEEN_PLACE should flag");
        assert(DiagHeuristics.IsSpinningRagdollOrFloatingWeapon(-9999f, 10000f, 12f), "UNSEEN_PLACE weapon should flag");
        assert(DiagHeuristics.IsSainVisionCoroutineDead(12, 8, 2, 5), "Frozen SAIN bots should flag");
        assert(DiagHeuristics.IsZombieEnvironmentTriggerGroup(true, true, true), "Zombie trigger group should flag");

        string coroStack = "NullReferenceException\n  at SAIN.Components.VisionRaycastJob+<UpdateEFTVision>d__12.MoveNext ()\n  at UnityEngine.SetupCoroutine.InvokeMoveNext (System.Collections.IEnumerator enumerator)";
        assert(DiagHeuristics.IsCoroutineKillStack(coroStack, out string coroMethod), "Coroutine kill should detect");
        assert(coroMethod.Contains("UpdateEFTVision"), $"Expected UpdateEFTVision, got '{coroMethod}'");

        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.Interactive.CorpseRagdoll", "ApplyImpulse") == "Ragdoll / Corpse / Death", "Subsystem classification failed");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.Player", "OnDead") == "Ragdoll / Corpse / Death", "OnDead should map to Ragdoll/Death subsystem");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.InventoryLogic.Item", "Clone") == "Inventory / Items / Traders", "InventoryLogic should map to Inventory / Items / Traders");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.Hideout.HideoutController", "Init") == "Hideout", "Hideout should map to Hideout");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.HealthSystem.ActiveHealthController", "DoPain") == "Health / Damage / Stamina", "HealthSystem should map to Health / Damage / Stamina");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.Interactive.Door", "Interact") == "World / Doors / Exfils / Airdrops", "Door should map to World / Doors / Exfils / Airdrops");
        assert(DiagHeuristics.ClassifyHarmonySubsystem("EFT.GameWorld", "OnGameStarted") == "Raid Lifecycle / Pools / Loading", "GameWorld should map to Raid Lifecycle / Pools / Loading");
    }

    private static void TestSignalAnalyzer(Action<bool, string> assert)
    {
        // 1. Synthetic 203.11 ms (~4.9235 Hz) +1.5 ms square wave on 7.0 ms baseline (40s @ 120 FPS)
        var waveRows = new List<FrameRow>();
        var rng = new Random(42);
        double t = 0.0;
        for (int i = 0; i < 4800; i++)
        {
            double phase = (t % 0.20311) / 0.20311;
            double mod = phase < 0.5 ? 1.5 : 0.0;
            double noise = (rng.NextDouble() - 0.5) * 0.25;
            double dt = 6.8 + mod + noise;
            waveRows.Add(new FrameRow
            {
                Frame = i + 1,
                TimeS = t,
                DtMs = dt,
                MainThreadMs = dt,
                RenderThreadMs = 5.0 + mod,
                StageUpdateMs = 1.8 + mod,
                StagePrelateMs = 1.2,
                StagePostlateMs = 2.6,
                StagePresentWaitMs = 0.8,
                DrawCalls = 1200,
                CamCount = 1,
                BotsAlive = 10,
                PhysicsBodies = 0
            });
            t += dt / 1000.0;
        }
        var waves = SignalAnalyzer.DetectPeriodicCadence(waveRows);
        assert(waves.Count >= 1, "Expected 203ms periodic wave to be detected");
        assert(Math.Abs(waves[0].PeriodMs - 203.11) < 12.0, $"Expected ~203ms period, got {waves[0].PeriodMs}ms");
        assert(waves[0].DominantStage == "stage_update_ms", $"Expected stage_update_ms modulation, got {waves[0].DominantStage}");

        // 2. Clean white noise should NOT trigger periodic wave
        var cleanRows = new List<FrameRow>();
        t = 0.0;
        for (int i = 0; i < 4800; i++)
        {
            double dt = 6.0 + (rng.NextDouble() - 0.5) * 0.6;
            cleanRows.Add(new FrameRow
            {
                Frame = i + 1,
                TimeS = t,
                DtMs = dt,
                MainThreadMs = dt,
                RenderThreadMs = 4.5,
                StageUpdateMs = 1.6,
                StagePrelateMs = 1.1,
                StagePostlateMs = 2.3,
                StagePresentWaitMs = 0.9,
                DrawCalls = 1200,
                CamCount = 1
            });
            t += dt / 1000.0;
        }
        assert(SignalAnalyzer.DetectPeriodicCadence(cleanRows).Count == 0, "Clean white noise should not trigger periodic wave");

        // 3. 2s step change: stage_update_ms jumps +2.74 ms at t=15s with physics_bodies 0->1
        var stepRows = new List<FrameRow>();
        t = 0.0;
        for (int i = 0; i < 3600; i++)
        {
            bool after = t >= 15.0;
            double upd = after ? 4.54 : 1.80;
            double dt = after ? 10.5 : 7.7;
            stepRows.Add(new FrameRow
            {
                Frame = i + 1,
                TimeS = t,
                DtMs = dt,
                StageUpdateMs = upd,
                StagePrelateMs = 1.2,
                StagePostlateMs = 2.5,
                StagePresentWaitMs = 0.5,
                DrawCalls = 1300,
                BotsAlive = 14,
                PhysicsBodies = after ? 1 : 0,
                CamCount = 1
            });
            t += dt / 1000.0;
        }
        var steps = SignalAnalyzer.DetectStageStepChanges(stepRows);
        assert(steps.Any(s => s.Metric == "stage_update_ms" && s.DeltaMs > 2.0 && s.CorrelatedChanges.Contains("physics_bodies 0->1")),
            "Expected stage_update_ms step change with physics_bodies 0->1 correlation");

        // 4. High-FPS 10s periodic 30ms micro-stutter on 6.5 ms baseline
        var microRows = new List<FrameRow>();
        t = 0.0;
        double nextSpike = 10.0;
        for (int i = 0; i < 9000; i++)
        {
            double dt = 6.5;
            if (t >= nextSpike)
            {
                dt = 31.0;
                nextSpike += 10.0;
            }
            microRows.Add(new FrameRow { Frame = i + 1, TimeS = t, DtMs = dt, CamCount = 1 });
            t += dt / 1000.0;
        }
        var chains = SignalAnalyzer.DetectPeriodicSpikeChains(microRows);
        assert(chains.Any(c => c.Band == "micro" && Math.Abs(c.PeriodSec - 10.0) < 0.6), "Expected 10s micro-stutter chain");

        // 5. Draw-call covariate diff (VoidIvory-style)
        var covDiff = SignalAnalyzer.CompareCovariateMatched(cleanRows, waveRows);
        assert(covDiff.Count == 1 && covDiff[0].BucketLabel == "1000-1400" && covDiff[0].DeltaP50Ms > 0.8, "Expected 1000-1400 covariate bucket diff");
    }

    private static void TestKnownIssuesEngine(Action<bool, string> assert)
    {
        var catalog = KnownIssuesEngine.LoadEmbeddedCatalog();
        assert(catalog.Rules.Count >= 6, "Expected embedded known_issues.json rules");

        var summary = new BundleSummary
        {
            System = new SystemSummaryDto
            {
                CpuLogicalCores = 12,
                ActiveLogicalCores = 6,
                ProcessAffinityMask = "0x555",
                OnlyPhysicalCoresSetting = true,
                AutoEmptyWorkingSet = true,
                SystemRamMb = 32768
            },
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Name = "EngineFixes", Version = "0.30.0" },
                new() { Guid = "com.sptvramcleaner", Name = "SPTVRAMCleaner", Version = "1.1.0" },
                new() { Guid = "com.maschine.RaidMenuCleanupFix", Name = "maschine-RaidMenuCleanupFix", Version = "2.0.0" },
                new() { Guid = "com.janky.hollywoodfx", Name = "HollywoodFX", Version = "3.0.0" },
                new() { Guid = "com.hysocs.ragdollkinetics", Name = "RagdollKinetics", Version = "1.2.0" }
            },
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.janky.hollywoodfx", Section = "08. Ragdoll Effects", Key = "Enable Ragdoll Effects", Value = "false", DefaultValue = "true", IsDefault = false },
                new() { Guid = "com.janky.hollywoodfx", Section = "01. Gore", Key = "Enable Gore Effects", Value = "true", DefaultValue = "true", IsDefault = true }
            },
            TopErrors = new List<ErrorSummaryItemDto>
            {
                new()
                {
                    Count = 1,
                    AttributedAssembly = "SAIN",
                    KillsCoroutine = true,
                    CoroutineMethod = "SAIN.Components.VisionRaycastJob+<UpdateEFTVision>d__12.MoveNext",
                    Message = "NullReferenceException"
                }
            }
        };

        KnownIssuesEngine.EvaluateInto(summary, catalog);
        assert(!summary.Findings.Any(f => f.Id == "CONFLICT_ENGINEFIXES_MEMORY_OVERLAP"), "SPTVRAMCleaner and RaidMenuCleanupFix must NOT false-positive");
        assert(summary.Findings.Any(f => f.Id == "CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_GORE"), "Expected HollywoodFX Gore advisory when Ragdoll=false & Gore=true");
        assert(summary.Findings.Any(f => f.Id == "HAZARD_LOW_CORE_AFFINITY"), "Expected HAZARD_LOW_CORE_AFFINITY");
        assert(summary.Findings.Any(f => f.Id == "ADVISORY_AUTOMATIC_RAM_CLEANER"), "Expected ADVISORY_AUTOMATIC_RAM_CLEANER");
        assert(summary.Findings.Any(f => f.Id.StartsWith("COROUTINE_KILLED_")), "Expected COROUTINE_KILLED HIGH finding");

        // FTFX < 2.0.0 vs 2.0.2 and FuckThisCulling + CullShadowProxies rules
        var sFtfxOld = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Name = "EngineFixes", Version = "0.34.2" },
                new() { Guid = "com.rootdarkarchon.fuckthesefx", Name = "Fuck These FX", Version = "1.9.4" },
                new() { Guid = "com.rootdarkarchon.fuckthisculling", Name = "FuckThisCulling", Version = "1.0.0" }
            }
        };
        KnownIssuesEngine.EvaluateInto(sFtfxOld, catalog);
        assert(sFtfxOld.Findings.Any(f => f.Id == "CONFLICT_FTFX_LEGACY_ENGINEFIXES"), "Expected legacy FTFX < 2.0.0 conflict with EngineFixes >= 0.33");
        assert(sFtfxOld.Findings.Any(f => f.Id == "CONFLICT_FTHISCULLING_SHADOWPROXIES"), "Expected FuckThisCulling conflict when shadow proxy culling is default/ON");

        var sFtfxNew = new BundleSummary
        {
            Mods = new List<ModEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Name = "EngineFixes", Version = "0.34.2" },
                new() { Guid = "com.rootdarkarchon.fuckthesefx", Name = "Fuck These FX", Version = "2.0.2" },
                new() { Guid = "com.rootdarkarchon.fuckthisculling", Name = "FuckThisCulling", Version = "1.0.0" }
            },
            Configs = new List<ConfigEntryDto>
            {
                new() { Guid = "com.odt.enginefixes", Section = "2. Visibility, Lighting, and Shadows", Key = "Skip out-of-range hidden shadow meshes", Value = "False", DefaultValue = "True", IsDefault = false }
            }
        };
        KnownIssuesEngine.EvaluateInto(sFtfxNew, catalog);
        assert(!sFtfxNew.Findings.Any(f => f.Id == "CONFLICT_FTFX_LEGACY_ENGINEFIXES"), "FTFX 2.0.2 must NOT trigger legacy FTFX conflict");
        assert(!sFtfxNew.Findings.Any(f => f.Id == "CONFLICT_FTHISCULLING_SHADOWPROXIES"), "Disabling Skip out-of-range hidden shadow meshes must suppress FuckThisCulling conflict");

        // Hang context classification (TimeHasCome / FinalCountdown / menu vs BattleUI)
        assert(DiagHeuristics.IsLoadingOrPreRaidScreen("TimeHasCome"), "TimeHasCome must be treated as loading screen");
        assert(DiagHeuristics.IsLoadingOrPreRaidScreen("FinalCountdown"), "FinalCountdown must be treated as loading screen");
        assert(!DiagHeuristics.IsLoadingOrPreRaidScreen("BattleUI"), "BattleUI is active gameplay, not loading");
        assert(DiagHeuristics.IsNonGameplayHangContext("raid", "TimeHasCome"), "Legacy raid+TimeHasCome must classify as non-gameplay");
        assert(DiagHeuristics.IsNonGameplayHangContext("menu", "MainMenu"), "menu context must classify as non-gameplay");
        assert(!DiagHeuristics.IsNonGameplayHangContext("raid", "BattleUI"), "raid+BattleUI must classify as gameplay");
    }

    private static void TestRenderers(Action<bool, string> assert)
    {
        var s = new BundleSummary
        {
            System = new SystemSummaryDto
            {
                CaptureId = "test_cap",
                Map = "bigmap",
                InRaid = true,
                Cpu = "Ryzen 7 9800X3D",
                Gpu = "RTX 4080 SUPER",
                ClientModsCount = 171
            },
            GameplayFreezes = 1,
            LoadingStalls = 2,
            GameplayHitches = 3,
            LoadingHitches = 14,
            SampledHitches = 17,
            TopErrors = new List<ErrorSummaryItemDto>
            {
                new() { Count = 2, AttributedAssembly = "TestMod", Message = "Evil </script><script>alert(1)</script>" }
            }
        };
        string md = SummaryMarkdownRenderer.Render(s);
        assert(md.Contains("# ODT-Telemetry Summary: test_cap") && md.Contains("TestMod"), "SUMMARY.md render failed");
        assert(md.Contains("1 gameplay freeze(s), 2 load/menu stall(s), 3 gameplay hitch(es) (14 load/menu)"), "SUMMARY.md must render split gameplay vs load/menu hitches");

        string html = ReportHtmlRenderer.Render(s);
        assert(html.Contains("<!DOCTYPE html>") && html.Contains("ODT-Telemetry"), "REPORT.html render failed");
        assert(!html.Contains("Evil </script><script>"), "REPORT.html must escape </script> sequences in embedded JSON");
    }

    private static void TestPrivacyCanaryAllArtifacts(Action<bool, string> assert)
    {
        var ctx = new ScrubContext
        {
            UserProfileDir = @"C:\Users\SecretWinUser",
            GameRootDir = @"D:\MySecretSptFolder",
            ProfileId = "6b0be48d62177fa258cb1f8a",
            ProfileNickname = "RealPlayerAlias",
            MachineName = "ODT-SECRET-PC"
        };

        string[] canaries =
        {
            "SecretWinUser",
            "MySecretSptFolder",
            "6b0be48d62177fa258cb1f8a",
            "bazziteuser",
            "supersecret_session_999",
            "SUPERSECRETWEBHOOKTOKEN123",
            "192.168.1.42",
            "ODT-SECRET-PC"
        };

        var artifacts = new Dictionary<string, (string Content, bool IsJson)>
        {
            ["SUMMARY.md"] = (
                "Path C:\\Users\\SecretWinUser\\AppData and /home/bazziteuser/.local/share/Steam and Z:\\home\\bazziteuser\\SPT\n" +
                "Root D:\\MySecretSptFolder\\EscapeFromTarkov.exe on ODT-SECRET-PC profile 6b0be48d62177fa258cb1f8a\n" +
                "PHPSESSID=supersecret_session_999 https://discord.com/api/webhooks/123456/SUPERSECRETWEBHOOKTOKEN123 192.168.1.42:6969",
                false),
            ["configs.json"] = (
                "{\"entries\":[{\"guid\":\"test\",\"section\":\"Auth\",\"key\":\"WebhookUrl\",\"value\":\"https://discord.com/api/webhooks/123456/SUPERSECRETWEBHOOKTOKEN123\"}," +
                "{\"guid\":\"test\",\"section\":\"Net\",\"key\":\"Path\",\"value\":\"C:\\\\Users\\\\SecretWinUser D:\\\\MySecretSptFolder /home/bazziteuser/x 192.168.1.42:6969 6b0be48d62177fa258cb1f8a PHPSESSID=supersecret_session_999 ODT-SECRET-PC\"}]}",
                true),
            ["crash_raw.json"] = (
                "{\"captured_utc\":\"2026-12-13T00:00:00Z\",\"wine_proton\":\"Wine 9.0\",\"black_box_breadcrumbs\":[\"Loaded Z:\\\\home\\\\bazziteuser\\\\SPT\",\"C:\\\\Users\\\\SecretWinUser\\\\AppData\",\"D:\\\\MySecretSptFolder\",\"6b0be48d62177fa258cb1f8a\",\"192.168.1.42:6969\",\"PHPSESSID=supersecret_session_999\",\"ODT-SECRET-PC\",\"https://discord.com/api/webhooks/1/SUPERSECRETWEBHOOKTOKEN123\"]}",
                true),
            ["logs/LogOutput.log"] = (
                "[Info] Host ODT-SECRET-PC C:\\Users\\SecretWinUser\\AppData /home/bazziteuser/pfx D:\\MySecretSptFolder\\BepInEx\n" +
                "[Info] Cookie: PHPSESSID=supersecret_session_999 connecting to 192.168.1.42:6969 profile=6b0be48d62177fa258cb1f8a https://discord.com/api/webhooks/1/SUPERSECRETWEBHOOKTOKEN123",
                false),
            ["REPORT.html"] = (
                ReportHtmlRenderer.RenderFromJson(
                    PrivacyScrubber.ScrubText(
                        "{\"system\":{\"capture_id\":\"cap\",\"os\":\"C:\\\\Users\\\\SecretWinUser /home/bazziteuser D:\\\\MySecretSptFolder ODT-SECRET-PC 6b0be48d62177fa258cb1f8a PHPSESSID=supersecret_session_999 192.168.1.42:6969 https://discord.com/api/webhooks/1/SUPERSECRETWEBHOOKTOKEN123\"}}",
                        ctx,
                        isJson: true)),
                false)
        };

        assert(PrivacyScrubber.IsScrubbableFileExtension("REPORT.html"), "REPORT.html must be recognized as scrubbable extension");

        foreach (var kv in artifacts)
        {
            string scrubbed = kv.Key == "REPORT.html"
                ? kv.Value.Content
                : PrivacyScrubber.ScrubText(kv.Value.Content, ctx, isJson: kv.Value.IsJson);
            foreach (string canary in canaries)
            {
                assert(!scrubbed.Contains(canary, StringComparison.OrdinalIgnoreCase),
                    $"Privacy canary '{canary}' leaked inside scrubbed artifact '{kv.Key}'!");
            }
        }
    }

    private static void TestV2ArchitectureInvariants(string modRoot, Action<bool, string> assert)
    {
        // Preloader: LoadLibraryW + public ILogListener, zero Chainloader Harmony patching
        string preloader = File.ReadAllText(Path.Combine(modRoot, "Preloader", "CrashPreloader.cs"), Encoding.UTF8);
        assert(preloader.Contains("LoadLibraryW") && preloader.Contains("ILogListener") && preloader.Contains("OdtCrash_Init"),
            "CrashPreloader.cs must use LoadLibraryW, public ILogListener, and OdtCrash_Init.");
        assert(!preloader.Contains("new Harmony("), "CrashPreloader.cs must NOT install fragile Chainloader Harmony patches.");

        // Native crash + GPU C modules included in OdtHangWatch.c
        string hangC = File.ReadAllText(Path.Combine(modRoot, "Native", "OdtHangWatch.c"), Encoding.UTF8);
        assert(hangC.Contains("#include \"hangwatch_crash.c\"") && hangC.Contains("#include \"hangwatch_gpu.c\""),
            "OdtHangWatch.c must include both hangwatch_crash.c and hangwatch_gpu.c.");

        string crashC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_crash.c"), Encoding.UTF8);
        assert(crashC.Contains("SetUnhandledExceptionFilter")
            && !crashC.Contains("AddVectoredExceptionHandler")
            && !crashC.Contains("AddVectoredContinueHandler"),
            "hangwatch_crash.c must use ONLY chained SetUnhandledExceptionFilter (NEVER VEH or VCH, which fire on Mono NRE signals).");

        string gpuC = File.ReadAllText(Path.Combine(modRoot, "Native", "hangwatch_gpu.c"), Encoding.UTF8);
        foreach (string exp in new[] { "OdtGpu_InitFromTexture", "OdtGpu_StartProbe", "OdtGpu_StopProbe", "OdtGpu_PollResultsJson", "OdtGpu_GetDeviceRemovedReason" })
            assert(gpuC.Contains(exp), $"hangwatch_gpu.c missing export '{exp}'.");

        // LiveInspector hardened features
        string insp = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LiveInspector.cs"), Encoding.UTF8);
        foreach (string tok in new[] { "ExecuteBatch", "include_non_public", "max_items", "<destroyed ", "SuggestMembers", "instance_id" })
            assert(insp.Contains(tok), $"LiveInspector.cs missing '{tok}'.");

        // SPT 5.0 ErrorWatchdog + Slim LeakWatchdog invariants
        string errWatch = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "ErrorWatchdogDomain.cs"), Encoding.UTF8);
        foreach (string tok in new[] { "throwing_frame_patchers", "ancestor_dmd_patchers", "FirstChanceException", "UnobservedTaskException", "IsCoroutineKillStack" })
            assert(errWatch.Contains(tok), $"ErrorWatchdogDomain.cs missing SPT 5.0 feature '{tok}'.");
        string leak = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "LeakWatchdogDomain.cs"), Encoding.UTF8);
        foreach (string tok in new[] { "RETAINED_IL2CPP_RAID_WRAPPERS", "IL2CPP_OBJECT_POOL_GROWTH", "ClassifyRetainedIl2CppWrapper" })
            assert(leak.Contains(tok), $"LeakWatchdogDomain.cs missing SPT 5.0 feature '{tok}'.");

        // BenchRunner shader A/B features
        string bench = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "BenchRunner.cs"), Encoding.UTF8);
        assert(bench.Contains("CameraPan") && bench.Contains("CaptureScreenshots"), "BenchRunner.cs missing CameraPan / CaptureScreenshots.");

        // Regression guards from live F10 + gpuprobe verification + SPT 5.0 IL2CPP interop anti-shadowing
        string bsb = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "BundleSummaryBuilder.cs"), Encoding.UTF8);
        assert(!bsb.Contains("]?["), "BundleSummaryBuilder.cs must NEVER chain JsonNode indexers (]?[ throws on null/primitive).");
        string gpr = File.ReadAllText(Path.Combine(modRoot, "Client", "Core", "GpuProbeRunner.cs"), Encoding.UTF8);
        assert(gpr.Contains("BeforeGBuffer") && gpr.Contains("BeforeForwardOpaque"),
            "GpuProbeRunner.cs must select BeforeGBuffer for DeferredShading and BeforeForwardOpaque for Forward.");

        string clientCsproj = File.ReadAllText(Path.Combine(modRoot, "Client", "Telemetry.Client.csproj"), Encoding.UTF8);
        assert(!clientCsproj.Contains("PackageReference Include=\"Newtonsoft.Json\"", StringComparison.OrdinalIgnoreCase),
            "Telemetry.Client.csproj must NEVER reference Newtonsoft.Json (shadows BepInEx\\interop\\Newtonsoft.Json.dll and breaks Fika/Harmony).");
        assert(!clientCsproj.Contains("CopyToOutputDirectory=\"PreserveNewest\" Link=\"Newtonsoft.Json.dll\"", StringComparison.OrdinalIgnoreCase),
            "Telemetry.Client.csproj must NEVER stage Newtonsoft.Json.dll to plugin output.");
        string testsCsproj = File.ReadAllText(Path.Combine(modRoot, "Tests", "Telemetry.Tests", "Telemetry.Tests.csproj"), Encoding.UTF8);
        assert(!testsCsproj.Contains("PackageReference Include=\"Newtonsoft.Json\"", StringComparison.OrdinalIgnoreCase),
            "Telemetry.Tests.csproj must not depend on Newtonsoft.Json.");
        string pkgScript = File.ReadAllText(Path.Combine(modRoot, "tools", "package.ps1"), Encoding.UTF8);
        assert(!pkgScript.Contains("(Join-Path $pluginStage 'Newtonsoft.Json.dll')", StringComparison.OrdinalIgnoreCase)
            && pkgScript.Contains("'Newtonsoft.Json.dll'", StringComparison.OrdinalIgnoreCase),
            "tools/package.ps1 must forbid Newtonsoft.Json.dll in staged packages.");
        string coreDomain = File.ReadAllText(Path.Combine(modRoot, "Client", "Domains", "CoreDomain.cs"), Encoding.UTF8);
        assert(coreDomain.Contains("INTEROP_SHADOW_DLL:Newtonsoft.Json.dll", StringComparison.Ordinal),
            "CoreDomain.AuditInstallHygiene must detect plugins shipping shadowing Newtonsoft.Json.dll.");
    }

    private static void TestNativeProbeSpecParser(Action<bool, string> assert)
    {
        var t1 = NativeProbeSpecParser.ParseTarget("UnityPlayer.dll!0x0F94950");
        assert(t1.Module == "UnityPlayer.dll" && t1.RvaOrAddr == 0x0F94950UL, "Bang target parse failed");

        var t2 = NativeProbeSpecParser.ParseTarget("GameAssembly.dll+0x66AFE0");
        assert(t2.Module == "GameAssembly.dll" && t2.RvaOrAddr == 0x66AFE0UL, "Plus target parse failed");

        var t3 = NativeProbeSpecParser.ParseTarget("0x7FFF5A820000");
        assert(t3.Module == "" && t3.RvaOrAddr == 0x7FFF5A820000UL, "Raw address target parse failed");

        var eNone = NativeProbeSpecParser.ParseSampleExpr("none");
        assert(eNone.SampleKind == ParsedNativeSampleExpr.SampleNone, "none expr");

        var eReg = NativeProbeSpecParser.ParseSampleExpr("edx");
        assert(eReg.SampleKind == ParsedNativeSampleExpr.SampleReg && eReg.RegIndex == 2 && eReg.ValueType == ParsedNativeSampleExpr.ValI32, "edx expr");

        var eRegOv = NativeProbeSpecParser.ParseSampleExpr("r8d:u32");
        assert(eRegOv.SampleKind == ParsedNativeSampleExpr.SampleReg && eRegOv.RegIndex == 8 && eRegOv.ValueType == ParsedNativeSampleExpr.ValU32, "r8d:u32 expr");

        var eD1 = NativeProbeSpecParser.ParseSampleExpr("[rcx+0x18]:u32");
        assert(eD1.SampleKind == ParsedNativeSampleExpr.SampleDeref1 && eD1.RegIndex == 1 && eD1.Offset1 == 0x18 && eD1.ValueType == ParsedNativeSampleExpr.ValU32, "[rcx+0x18]:u32 expr");

        var eD2 = NativeProbeSpecParser.ParseSampleExpr("[[rcx+0x8]-0x10]:i32");
        assert(eD2.SampleKind == ParsedNativeSampleExpr.SampleDeref2 && eD2.RegIndex == 1 && eD2.Offset1 == 0x8 && eD2.Offset2 == -0x10 && eD2.ValueType == ParsedNativeSampleExpr.ValI32, "deref2 expr");

        var eRet = NativeProbeSpecParser.ParseSampleExpr("retaddr");
        assert(eRet.SampleKind == ParsedNativeSampleExpr.SampleDeref1 && eRet.RegIndex == 4 && (eRet.Flags & ParsedNativeSampleExpr.FlagRetAddr) != 0, "retaddr expr");

        var hex = NativeProbeSpecParser.ParseHexBytes("48 89 5C 24 08");
        assert(hex.Length == 5 && hex[0] == 0x48 && hex[4] == 0x08, "ParseHexBytes");

        var ch = NativeProbeSpecParser.ParseChainOffsets("0x8,-0x10,24");
        assert(ch.Length == 3 && ch[0] == 8 && ch[1] == -16 && ch[2] == 24, "ParseChainOffsets");

        bool threw = false;
        try { NativeProbeSpecParser.ParseSampleExpr("[badreg+0x8]"); } catch (ArgumentException) { threw = true; }
        assert(threw, "Invalid register must throw ArgumentException");
    }

    private static void TestNativeAotGoldenZip(string modRoot, Action<bool, string> assert)
    {
        string exe = Path.Combine(modRoot, "Host", "bin", "Release", "net10.0", "win-x64", "publish", "telem.exe");
        if (!File.Exists(exe))
            exe = Path.Combine(modRoot, "Host", "bin", "Debug", "net10.0", "telem.exe");
        assert(File.Exists(exe), $"telem.exe binary not found at {exe}");

        string tmpDir = Path.Combine(Path.GetTempPath(), "odt_telem_golden_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmpDir);
        string zipPath = Path.Combine(tmpDir, "20261213-070000_bigmap_replay.zip");
        try
        {
            using (var fs = File.Create(zipPath))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, new UTF8Encoding(false)))
            {
                void AddEntry(string rel, string text)
                {
                    var e = za.CreateEntry(rel);
                    using var sw = new StreamWriter(e.Open(), new UTF8Encoding(false));
                    sw.Write(text);
                }

                // Minimal 70-col v2 frames.csv
                var csv = new StringBuilder();
                csv.AppendLine("qpc_ticks,frame,time_s,phase_idx,is_settle,dt_ms,main_thread_ms,draw_calls,setpass,shadow_casters,batches,skinned_meshes,cam_count,main_total_ms,main_cull_ms,main_draw_ms,optic_total_ms,optic_cull_ms,optic_draw_ms,other_cams_ms,stage_early_ms,stage_fixed_ms,stage_update_ms,stage_prelate_ms,stage_postlate_ms,gc_gen0_delta,mono_heap_mb,gc_mode,is_scoped,cam_turn_deg,pos_x,pos_y,pos_z,yaw,pitch,sun_alt,clouds,fog,rain,sun_intensity,sun_shadows,shadow_cascades,shadow_dist,lod_bias,indoor,bots_alive,bots_active,bots_combat,bots_visible,bots_30m,bots_80m,bots_loading,bots_delayed,ragdolls_active,animators_active,smoothie_lod_skipped,distant_shadow_rem,render_thread_ms,stage_present_wait_ms,vram_local_mb,vram_nonlocal_mb,vram_budget_mb,gpu_util_pct,gpu_clock_mhz,gpu_temp_c,gpu_throttle_mask,physics_bodies,physics_sim_active,bots_dormant,first_chance_exc_rate");
                for (int i = 0; i < 60; i++)
                {
                    double dt = i == 30 ? 45.0 : 7.5;
                    csv.AppendLine($"{10000000L + i * 75000L},{i + 1},{(i * 0.0075):F4},-1,0,{dt:F3},{dt:F3},1200,400,300,900,40,1,3.0,1.0,2.0,0,0,0,0,0.2,0.5,2.0,1.1,2.5,0,2100.0,0,0,0.5,0,0,0,0,0,30,0.2,0.01,0,1.0,2,2,80,2.0,0,12,8,1,3,1,4,0,0,0,10,50,0,5.5,0.6,6200,200,15000,72,2700,62,0,1,1,4,0");
                }
                AddEntry("frames.csv", csv.ToString());
                AddEntry("status.json", "{\"captured_at_utc\":\"2026-12-13T07:00:00Z\",\"status\":{\"version\":\"2.0.0\",\"map\":\"bigmap\",\"in_raid\":true},\"system\":{\"app_version\":\"0.16.9.40743\",\"unity_version\":\"2022.3.43f1\",\"cpu\":\"Ryzen 7 9800X3D\",\"cpu_cores\":16,\"gpu\":\"RTX 4080 SUPER\",\"gpu_vram_mb\":16045,\"system_ram_mb\":65110,\"cpu_affinity\":{\"process_mask_hex\":\"0x5555\",\"active_logical_cores\":8,\"total_logical_cores\":16,\"eft_only_physical_cores_setting\":true},\"eft_game\":{\"auto_empty_working_set\":true},\"memory\":{\"process_private_mb\":24000,\"mono_used_mb\":2100,\"dxgi_vram_usage_mb\":6200,\"dxgi_vram_budget_mb\":15000,\"dxgi_vram_nonlocal_usage_mb\":200,\"gc_mode\":\"Disabled\"}}}");
                AddEntry("snapshots/mods.json", "{\"count\":2,\"mods\":[{\"guid\":\"com.janky.hollywoodfx\",\"name\":\"HollywoodFX\",\"version\":\"3.0.0\"},{\"guid\":\"com.hysocs.ragdollkinetics\",\"name\":\"RagdollKinetics\",\"version\":\"1.2.0\"}]}");
                AddEntry("snapshots/configs.json", "{\"count\":1,\"entries\":[{\"guid\":\"com.janky.hollywoodfx\",\"plugin_name\":\"HollywoodFX\",\"section\":\"08. Ragdoll\",\"key\":\"Enable Ragdoll Effects\",\"value\":\"true\",\"default_value\":\"true\",\"is_default\":true}]}");
                AddEntry("snapshots/errors.json", "{\"total_errors\":1,\"errors\":[{\"count\":1,\"source\":\"unity:Exception\",\"attributed_assembly\":\"TestMod\",\"top_mod_frame\":\"TestMod.Update\",\"sample_message\":\"NullReferenceException: boom\",\"sample_stack\":\"  at TestMod.Update()\"}]}");
                AddEntry("snapshots/harmony.json", "{\"total_collisions\":1,\"collisions\":[{\"target\":\"EFT.Player.OnDead\",\"subsystem\":\"Ragdoll / Corpse / Death\",\"owners\":[\"com.janky.hollywoodfx\",\"com.hysocs.ragdollkinetics\"]}],\"subsystem_suspects\":[{\"subsystem\":\"Ragdoll / Corpse / Death\",\"mods\":[\"com.janky.hollywoodfx\",\"com.hysocs.ragdollkinetics\"],\"patched_method_count\":2,\"same_method_collisions\":1}]}");
            }

            string RunCli(string args)
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                string stdout = p!.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(15000);
                assert(p.ExitCode == 0, $"telem.exe {args} exited {p.ExitCode}: {stderr}");
                return stdout;
            }

            string repOut = RunCli($"report \"{zipPath}\" --html");
            assert(repOut.Contains("CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_RAGDOLL") || repOut.Contains("HollywoodFX"),
                "Golden zip report must detect HollywoodFX + RagdollKinetics conflict");
            assert(repOut.Contains("ADVISORY_AUTOMATIC_RAM_CLEANER"), "Golden zip report must detect AutoEmptyWorkingSet");
            assert(File.Exists(Path.Combine(tmpDir, "20261213-070000_bigmap_replay_REPORT.html")), "Expected generated REPORT.html");

            string errOut = RunCli($"errors \"{zipPath}\" --exclude-noise");
            assert(errOut.Contains("TestMod"), "Golden zip errors command must show TestMod");

            string harmOut = RunCli($"harmony \"{zipPath}\" --subsystems");
            assert(harmOut.Contains("Ragdoll / Corpse / Death"), "Golden zip harmony --subsystems must show Ragdoll subsystem");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
