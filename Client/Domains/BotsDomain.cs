using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;
using UnityEngine;

namespace OdtTelemetry.Domains;

internal sealed class BotsDomain : ITelemetryDomain, IMutatorHandler
{
    private const string PauseHarmonyId = "com.odt.telemetry.bots.pauseai";

    private static volatile bool _aiPaused;
    private static Harmony _pauseHarmony;

    private readonly Plane[] _frustumPlanes = new Plane[6];

    public string Name => "bots";
    public string Prefix => "eft:Bots.";
    public string Description => "Bot AI controls (eft:Bots.PauseAI)";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("bots", SnapshotBots);
        registry.RegisterAction("bots", "pause_ai", ActionPauseAi);
        registry.RegisterAction("bots", "clear", ActionClearBots);
        registry.RegisterAction("bots", "spawn", ActionSpawnBots);
        registry.RegisterMutator(this);
        registry.RegisterProbePreset("bot_update", BuildBotUpdateProbe);
        registry.RegisterProbePreset("physics_casts", BuildPhysicsCastsProbe);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        scalars.BotsAlive = 0;
        scalars.BotsActive = 0;
        scalars.BotsCombat = 0;
        scalars.BotsVisible = 0;
        scalars.BotsWithin30m = 0;
        scalars.BotsWithin80m = 0;
        scalars.BotsLoading = 0;
        scalars.BotsDelayed = 0;
        scalars.RagdollsActive = 0;
        scalars.AnimatorsActive = 0;

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (gw != null && gw._allPlayersEverExisted != null)
        {
            int ragdolls = 0;
            foreach (var kv in gw._allPlayersEverExisted)
            {
                var p = kv.Value;
                if (p == null) continue;
                var corpse = p.Corpse;
                if (corpse != null && corpse.HasRagdoll && corpse.Ragdoll != null && !corpse.Ragdoll._isPhysicsDone)
                {
                    ragdolls++;
                }
            }
            scalars.RagdollsActive = ragdolls;
        }

        BotsController botsController = GetBotsController();
        if (botsController == null) return;

        BotSpawner spawner = botsController.BotSpawner;
        if (spawner != null)
        {
            int creatorLoading = spawner._botCreator?.BotsLoading ?? 0;
            scalars.BotsLoading = BotCreationData.ProfilesLoadingProcess + creatorLoading;
            int waitCount = spawner.SpawnDelaysService?.WaitCount ?? 0;
            scalars.BotsDelayed = creatorLoading + waitCount;
        }

        var botSet = botsController.Bots?._botOwners;
        if (botSet == null || botSet.Count == 0) return;

        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam)
        {
            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
        }

        bool hasRefPos = hasCam || (gw?.MainPlayer != null);
        Vector3 refPos = hasCam
            ? cam.transform.position
            : (gw?.MainPlayer != null ? gw.MainPlayer.Position : Vector3.zero);

        int alive = 0;
        int active = 0;
        int combat = 0;
        int visible = 0;
        int within30 = 0;
        int within80 = 0;
        int animActive = 0;

        foreach (BotOwner bot in botSet)
        {
            if (bot == null) continue;
            Player player = bot.GetPlayer;
            if (player == null) continue;
            var health = player.HealthController;
            if (bot.IsDead || health == null || !health.IsAlive) continue;

            alive++;

            if (bot.BotState == EBotState.Active &&
                (bot.StandBy == null || bot.StandBy.StandByType != BotStandByType.paused))
            {
                active++;
            }

            if (bot.Memory != null && bot.Memory.HaveEnemy)
            {
                combat++;
            }

            Vector3 pos = player.Position;
            if (hasRefPos)
            {
                float sqrDist = (pos - refPos).sqrMagnitude;
                if (sqrDist <= 900f) within30++;
                if (sqrDist <= 6400f) within80++;
            }

            if (CheckBotVisible(player, pos, hasCam, out _, out _))
            {
                visible++;
            }

            IAnimator bodyAnim = GetSafeBodyAnimator(player);
            if (bodyAnim != null && bodyAnim.enabled)
            {
                animActive++;
            }
        }

        scalars.BotsAlive = alive;
        scalars.BotsActive = active;
        scalars.BotsCombat = combat;
        scalars.BotsVisible = visible;
        scalars.BotsWithin30m = within30;
        scalars.BotsWithin80m = within80;
        scalars.AnimatorsActive = animActive;
    }

    public void OnShutdown()
    {
        SetAiPaused(false);
    }

    // --- IMutatorHandler ---

    public bool CanHandle(string target)
        => string.Equals(target, "eft:Bots.PauseAI", StringComparison.OrdinalIgnoreCase);

    public object Get(string target)
    {
        if (!CanHandle(target)) throw new ArgumentException($"Unsupported bot mutator '{target}'.");
        return _aiPaused;
    }

    public void Set(string target, JToken value)
    {
        if (!CanHandle(target)) throw new ArgumentException($"Unsupported bot mutator '{target}'.");
        bool paused = value != null && value.Value<bool>();
        SetAiPaused(paused);
    }

    public void Restore(string target, object savedState)
    {
        if (!CanHandle(target)) return;
        SetAiPaused(savedState is bool b && b);
    }

    // --- Actions ---

    private object ActionPauseAi(JObject body)
    {
        bool paused = body.Value<bool?>("paused")
            ?? body.Value<bool?>("enabled")
            ?? !_aiPaused;
        SetAiPaused(paused);
        return new { ai_paused = _aiPaused };
    }

    private object ActionClearBots(JObject body)
    {
        BotsController botsController = GetBotsController();
        if (botsController == null || botsController.Bots == null)
        {
            return new { cleared = 0, failed = 0, active_remaining = 0, note = "No active BotsController" };
        }

        var snapshot = botsController.Bots.BotOwners.Where(b => b != null).ToList();
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        IBotGame botGame = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance : null;

        int cleared = 0;
        int failed = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            BotOwner bot = snapshot[i];
            if (bot == null) continue;
            try
            {
                Player player = bot.GetPlayer;
                if (bot.LeaveData != null && bot.BotsGroup?.BotGame != null)
                {
                    bot.LeaveData.RemoveFromMap();
                }
                else
                {
                    bot.Deactivate();
                    bot.Dispose();
                    if (botGame != null)
                    {
                        botGame.BotDespawn(bot);
                    }
                    else
                    {
                        botsController.BotDied(bot);
                        if (player != null) botsController.DestroyInfo(player);
                    }
                }

                if (gw != null && player != null && gw.RegisteredPlayers != null && gw.RegisteredPlayers.Contains(player))
                {
                    gw.UnregisterPlayer(player);
                }

                cleared++;
            }
            catch (Exception ex)
            {
                failed++;
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to clear bot {bot.Id}: {ex.Message}");
            }
        }

        int remaining = botsController.Bots.Count;
        EventBus.Emit("bots_clear", "bots", new { cleared, failed, active_remaining = remaining });
        return new { cleared, failed, active_remaining = remaining };
    }

    private object ActionSpawnBots(JObject body)
    {
        BotsController botsController = GetBotsController();
        BotSpawner spawner = botsController?.BotSpawner;
        if (spawner == null)
        {
            throw new InvalidOperationException("BotSpawner is unavailable (not in raid).");
        }

        int count = Math.Clamp(body.Value<int?>("count") ?? 5, 1, 30);
        string roleText = body.Value<string>("role") ?? "assault";
        string diffText = body.Value<string>("difficulty") ?? "normal";

        if (!Enum.TryParse<WildSpawnType>(roleText, ignoreCase: true, out var role))
        {
            throw new ArgumentException($"Unknown WildSpawnType '{roleText}'.");
        }
        if (!Enum.TryParse<BotDifficulty>(diffText, ignoreCase: true, out var difficulty))
        {
            throw new ArgumentException($"Unknown BotDifficulty '{diffText}'.");
        }

        var spawnParams = new BotSpawnParams();
        var task = spawner.SpawnBotByTypeForce(count, role, difficulty, spawnParams);
        task.ContinueWith(t =>
        {
            if (t.IsFaulted && t.Exception != null)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] SpawnBotByTypeForce faulted: {t.Exception.GetBaseException().Message}");
            }
        });

        EventBus.Emit("bots_spawn", "bots", new { count, role = role.ToString(), difficulty = difficulty.ToString() });
        return new
        {
            status = "spawning",
            requested = count,
            role = role.ToString(),
            difficulty = difficulty.ToString()
        };
    }

    // --- Snapshot ---

    private object SnapshotBots(Dictionary<string, string> query)
    {
        BotsController botsController = GetBotsController();
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (botsController == null)
        {
            return new
            {
                available = false,
                ai_paused = _aiPaused,
                bigbrain_summary = ReflectionBridge.GetBigBrainSummary(),
                bots = Array.Empty<object>()
            };
        }

        BotSpawner spawner = botsController.BotSpawner;
        int creatorLoading = spawner?._botCreator?.BotsLoading ?? 0;
        int waitCount = spawner?.SpawnDelaysService?.WaitCount ?? 0;

        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam)
        {
            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
        }

        bool hasRefPos = hasCam || (gw?.MainPlayer != null);
        Vector3 refPos = hasCam
            ? cam.transform.position
            : (gw?.MainPlayer != null ? gw.MainPlayer.Position : Vector3.zero);

        var rows = new List<object>();
        int aliveCount = 0;
        int activeCount = 0;
        int combatCount = 0;
        int visibleCount = 0;

        var botSet = botsController.Bots?._botOwners;
        if (botSet != null)
        {
            foreach (BotOwner bot in botSet)
            {
                if (bot == null) continue;
                Player player = bot.GetPlayer;
                bool isAlive = !bot.IsDead && player != null && player.HealthController != null && player.HealthController.IsAlive;
                if (isAlive) aliveCount++;

                bool isActive = isAlive && bot.BotState == EBotState.Active &&
                    (bot.StandBy == null || bot.StandBy.StandByType != BotStandByType.paused);
                if (isActive) activeCount++;

                bool hasEnemy = bot.Memory != null && bot.Memory.HaveEnemy;
                if (isAlive && hasEnemy) combatCount++;

                Vector3 pos = player != null ? player.Position : Vector3.zero;
                float dist = hasRefPos && player != null ? Vector3.Distance(pos, refPos) : -1f;
                bool inFrustum = false;
                bool rendererVisible = false;
                bool isVisible = player != null && CheckBotVisible(player, pos, hasCam, out inFrustum, out rendererVisible);
                if (isAlive && isVisible) visibleCount++;

                string profileId = bot.ProfileId ?? player?.ProfileId;
                var profile = player?.Profile;
                var info = profile?.Info;
                var settings = info?.Settings;

                string brainName = null;
                string activeLayer = null;
                string lastDecision = null;
                try
                {
                    brainName = bot.Brain?.BaseBrain?.ShortName();
                    activeLayer = bot.Brain?.ActiveLayerName();
                    if (string.IsNullOrEmpty(activeLayer))
                    {
                        activeLayer = bot.Brain?.BaseBrain?.CurLayerInfo?.Name();
                    }
                    lastDecision = bot.Brain?.LastDecision?.ToString();
                }
                catch { }

                IAnimator bodyAnim = GetSafeBodyAnimator(player);
                bool? animEnabled = null;
                string animCullMode = null;
                if (bodyAnim != null)
                {
                    try
                    {
                        animEnabled = bodyAnim.enabled;
                        animCullMode = bodyAnim.cullingMode.ToString();
                    }
                    catch { }
                }

                rows.Add(new
                {
                    id = bot.Id,
                    profile_id = profileId,
                    name = profile?.Nickname ?? bot.name,
                    role = settings?.Role.ToString(),
                    difficulty = settings?.BotDifficulty.ToString(),
                    side = info?.Side.ToString(),
                    alive = isAlive,
                    state = bot.BotState.ToString(),
                    standby = bot.StandBy?.StandByType.ToString(),
                    brain = brainName,
                    active_layer = activeLayer,
                    last_decision = lastDecision,
                    has_enemy = hasEnemy,
                    distance_m = dist >= 0f ? Math.Round(dist, 2) : -1.0,
                    in_frustum = inFrustum,
                    renderer_visible = rendererVisible,
                    update_queue = player?.UpdateQueue.ToString(),
                    animator_enabled = animEnabled,
                    animator_culling_mode = animCullMode,
                    sain = ReflectionBridge.GetSainBotInfo(profileId)
                });
            }
        }

        int ragdollsActive = 0;
        if (gw != null && gw._allPlayersEverExisted != null)
        {
            foreach (var kv in gw._allPlayersEverExisted)
            {
                var corpse = kv.Value?.Corpse;
                if (corpse != null && corpse.HasRagdoll && corpse.Ragdoll != null && !corpse.Ragdoll._isPhysicsDone)
                {
                    ragdollsActive++;
                }
            }
        }

        return new
        {
            available = true,
            spawner = new
            {
                max_bots = spawner?.MaxBots ?? 0,
                alive_and_loading = spawner != null && spawner._botCreator != null ? spawner.AliveAndLoadingBotsCount : aliveCount,
                all_with_delayed = spawner != null && spawner._botCreator != null && spawner.SpawnDelaysService != null
                    ? spawner.AllBotsWithDelayed
                    : aliveCount,
                bots_delayed = creatorLoading + waitCount,
                profiles_loading_process = BotCreationData.ProfilesLoadingProcess,
                creator_bots_loading = creatorLoading,
                spawn_delays_wait = waitCount,
                ai_paused = _aiPaused,
                bigbrain_summary = ReflectionBridge.GetBigBrainSummary()
            },
            counts = new
            {
                total_listed = rows.Count,
                alive = aliveCount,
                active = activeCount,
                combat = combatCount,
                visible = visibleCount,
                ragdolls_active = ragdollsActive
            },
            bots = rows
        };
    }

    // --- Probe Presets ---

    private ProbeSpec BuildBotUpdateProbe()
    {
        string acAsm = typeof(BotOwner).Assembly.GetName().Name;
        var targets = new List<ProbeTargetSpec>
        {
            new() { Assembly = acAsm, Type = typeof(BotOwner).FullName, Method = nameof(BotOwner.UpdateManual), Label = "BotOwner.UpdateManual" },
            new() { Assembly = acAsm, Type = typeof(AICoreController).FullName, Method = nameof(AICoreController.Update), Label = "AICoreController.Update" },
            new() { Assembly = acAsm, Type = typeof(BotOwner).FullName, Method = nameof(BotOwner.CalcGoal), Label = "BotOwner.CalcGoal" },
            new() { Assembly = acAsm, Type = typeof(LookSensor).FullName, Method = nameof(LookSensor.ManualUpdate), Label = "LookSensor.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotMover).FullName, Method = nameof(BotMover.ManualUpdate), Label = "BotMover.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotMover).FullName, Method = nameof(BotMover.ManualFixedUpdate), Label = "BotMover.ManualFixedUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotSteering).FullName, Method = nameof(BotSteering.ManualFixedUpdate), Label = "BotSteering.ManualFixedUpdate" },
            new()
            {
                Assembly = acAsm,
                Type = typeof(BotMemory).FullName,
                Method = nameof(BotMemory.ManualUpdate),
                Label = "BotMemory.ManualUpdate",
                ParameterTypes = new[] { typeof(float).AssemblyQualifiedName }
            },
            new() { Assembly = acAsm, Type = typeof(AimingManager).FullName, Method = nameof(AimingManager.ManualUpdate), Label = "AimingManager.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(ShootData).FullName, Method = nameof(ShootData.ManualUpdate), Label = "ShootData.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotWeaponManager).FullName, Method = nameof(BotWeaponManager.ManualUpdate), Label = "BotWeaponManager.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotDoorOpener).FullName, Method = nameof(BotDoorOpener.ManualUpdate), Label = "BotDoorOpener.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotMedecine).FullName, Method = nameof(BotMedecine.ManualUpdate), Label = "BotMedecine.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotDogFight).FullName, Method = nameof(BotDogFight.ManualUpdate), Label = "BotDogFight.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotStandBy).FullName, Method = nameof(BotStandBy.Update), Label = "BotStandBy.Update" }
        };

        var dynamicQueries = new (string Asm, string TypeSubstr, string Method)[]
        {
            ("SAIN", "BotManager", "Update"),
            ("SAIN", "SAINBotController", "Update"),
            ("SAIN", "BotComponent", "Update"),
            ("SAIN", "BotComponent", "ManualUpdate"),
            ("SAIN", "BotVision", "Update"),
            ("SAIN", "EnemyController", "Update"),
            ("BigBrain", "BrainManager", "Update"),
            ("BigBrain", "CustomLayer", "Update"),
            ("BigBrain", "CustomLogic", "Update"),
            ("ORBIT", "", "Update"),
            ("ORBIT", "", "ManualUpdate"),
            ("ORBIT", "", "FixedUpdate")
        };

        var seenDynamic = new HashSet<MethodBase>();
        int addedDynamic = 0;
        const int MaxDynamicTargets = 24;

        for (int q = 0; q < dynamicQueries.Length && addedDynamic < MaxDynamicTargets; q++)
        {
            var (asmSub, typeSub, methodName) = dynamicQueries[q];
            var found = ReflectionBridge.FindMethodsByTypePattern(asmSub, typeSub, methodName);
            for (int i = 0; i < found.Count && addedDynamic < MaxDynamicTargets; i++)
            {
                var m = found[i];
                if (m?.DeclaringType == null || !seenDynamic.Add(m)) continue;
                string mAsm = m.DeclaringType.Assembly.GetName().Name;
                string mType = m.DeclaringType.FullName;
                if (string.IsNullOrEmpty(mType)) continue;
                var ps = m.GetParameters();
                string[] pNames = ps.Length > 0
                    ? ps.Select(p => p.ParameterType.AssemblyQualifiedName).ToArray()
                    : null;

                targets.Add(new ProbeTargetSpec
                {
                    Assembly = mAsm,
                    Type = mType,
                    Method = m.Name,
                    Label = $"{mAsm}:{m.DeclaringType.Name}.{m.Name}",
                    ParameterTypes = pNames
                });
                addedDynamic++;
            }
        }

        return new ProbeSpec
        {
            Name = "bot_update",
            DurationSec = 5.0f,
            CaptureCallers = false,
            MaxStackWalks = 0,
            Targets = targets
        };
    }

    private ProbeSpec BuildPhysicsCastsProbe()
    {
        string physAsm = typeof(Physics).Assembly.GetName().Name;
        string physType = typeof(Physics).FullName;

        Type v3 = typeof(Vector3);
        Type ray = typeof(Ray);
        Type f32 = typeof(float);
        Type i32 = typeof(int);
        Type qti = typeof(QueryTriggerInteraction);
        Type hitRef = typeof(RaycastHit).MakeByRefType();
        Type colArr = typeof(Collider[]);

        ProbeTargetSpec Spec(string method, string label, params Type[] paramTypes) => new()
        {
            Assembly = physAsm,
            Type = physType,
            Method = method,
            Label = label,
            ParameterTypes = paramTypes.Select(t => t.AssemblyQualifiedName).ToArray()
        };

        // Verified against Unity 2022.3.43f1 UnityEngine.PhysicsModule.dll:
        // - 15 non-forwarding Physics.Raycast leaf overloads (excludes Raycast(Ray, out RaycastHit, float, int)
        //   which forwards to Raycast(Vector3, Vector3, out RaycastHit, float, int, QueryTriggerInteraction)).
        // - 2 terminal Linecast overloads (all shorter Linecast overloads forward into them).
        // - 1 terminal SphereCast overload (all 11 other SphereCast overloads forward into it).
        // - 1 terminal OverlapSphere overload & 1 terminal OverlapSphereNonAlloc overload.
        var targets = new List<ProbeTargetSpec>
        {
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,dist,mask,qti)", v3, v3, f32, i32, qti),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,dist,mask)", v3, v3, f32, i32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,dist)", v3, v3, f32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir)", v3, v3),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,hit,dist,mask,qti)", v3, v3, hitRef, f32, i32, qti),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,hit,dist,mask)", v3, v3, hitRef, f32, i32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,hit,dist)", v3, v3, hitRef, f32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(v3,dir,hit)", v3, v3, hitRef),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,dist,mask,qti)", ray, f32, i32, qti),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,dist,mask)", ray, f32, i32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,dist)", ray, f32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray)", ray),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,hit,dist,mask,qti)", ray, hitRef, f32, i32, qti),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,hit,dist)", ray, hitRef, f32),
            Spec(nameof(Physics.Raycast), "Physics.Raycast(ray,hit)", ray, hitRef),

            Spec(nameof(Physics.Linecast), "Physics.Linecast(bool)", v3, v3, i32, qti),
            Spec(nameof(Physics.Linecast), "Physics.Linecast(hit)", v3, v3, hitRef, i32, qti),

            Spec(nameof(Physics.SphereCast), "Physics.SphereCast", v3, f32, v3, hitRef, f32, i32, qti),
            Spec(nameof(Physics.OverlapSphere), "Physics.OverlapSphere", v3, f32, i32, qti),
            Spec(nameof(Physics.OverlapSphereNonAlloc), "Physics.OverlapSphereNonAlloc", v3, f32, colArr, i32, qti)
        };

        return new ProbeSpec
        {
            Name = "physics_casts",
            DurationSec = 5.0f,
            CaptureCallers = true,
            MaxStackWalks = 4000,
            Targets = targets
        };
    }

    // --- Helpers ---

    private static BotsController GetBotsController()
        => Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance?.BotsController : null;

    private bool CheckBotVisible(Player player, Vector3 pos, bool hasCam, out bool inFrustum, out bool rendererVisible)
    {
        inFrustum = hasCam && GeometryUtility.TestPlanesAABB(
            _frustumPlanes,
            new Bounds(pos + new Vector3(0f, 0.9f, 0f), new Vector3(0.8f, 1.8f, 0.8f)));

        rendererVisible = false;
        bool hasAnySkin = false;
        PlayerBody body = player.PlayerBody;
        if (body != null && body.BodySkins != null)
        {
            foreach (var skin in body.BodySkins.Values)
            {
                if (skin == null || skin._lods == null) continue;
                var lods = skin._lods;
                for (int i = 0; i < lods.Length; i++)
                {
                    var smr = lods[i]?.SkinnedMeshRenderer;
                    if (smr == null) continue;
                    hasAnySkin = true;
                    if (smr.isVisible)
                    {
                        rendererVisible = true;
                        break;
                    }
                }
                if (rendererVisible) break;
            }
        }

        return hasAnySkin ? rendererVisible : inFrustum;
    }

    private static IAnimator GetSafeBodyAnimator(Player player)
    {
        if (player == null) return null;
        try
        {
            if (AppEnvironment.Config.UseSpiritPlayer && player.Spirit != null && player.Spirit.IsActive)
            {
                return player.Spirit.BodyAnimatorWrapper;
            }
            var anims = player._animators;
            if (anims != null && anims.Length > 0) return anims[0];
        }
        catch { }
        return null;
    }

    private static void SetAiPaused(bool paused)
    {
        if (paused == _aiPaused && (!paused || _pauseHarmony != null)) return;

        if (paused)
        {
            if (_pauseHarmony == null)
            {
                var h = new Harmony(PauseHarmonyId);
                var prefix = new HarmonyMethod(typeof(BotsDomain), nameof(PauseAiPrefix));
                var updateManual = AccessTools.Method(typeof(BotOwner), nameof(BotOwner.UpdateManual));
                var coreUpdate = AccessTools.Method(typeof(AICoreController), nameof(AICoreController.Update));

                if (updateManual != null) h.Patch(updateManual, prefix: prefix);
                if (coreUpdate != null) h.Patch(coreUpdate, prefix: prefix);
                _pauseHarmony = h;
            }
            _aiPaused = true;
        }
        else
        {
            _aiPaused = false;
            var h = _pauseHarmony;
            _pauseHarmony = null;
            if (h != null)
            {
                try { h.UnpatchSelf(); }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] PauseAI UnpatchSelf error: {ex.Message}");
                }
            }
        }

        EventBus.Emit("bots_pause_ai", "bots", new { paused = _aiPaused });
    }

    private static bool PauseAiPrefix() => !_aiPaused;
}
