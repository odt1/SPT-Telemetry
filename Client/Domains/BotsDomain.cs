using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.CameraControl;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace OdtTelemetry.Domains;

internal sealed class BotsDomain : ITelemetryDomain, IMutatorHandler
{
    private const string PauseHarmonyId = "com.odt.telemetry.bots.pauseai";
    private const int MinDynamicMethodIlBytes = 16;

    private static volatile bool _aiPaused;
    private static Harmony _pauseHarmony;
    private static string[] _pausedTargets = Array.Empty<string>();
    private bool _wasInRaid;
    private int _prevBotsLoading;
    private int _peakBotsLoading;
    private long _botLoadStartQpc;

    private readonly Plane[] _frustumPlanes = new Plane[6];
    private readonly object _deathsLock = new();
    private readonly List<object> _recentDeaths = new(16);
    private const int MaxRecentDeaths = 16;
    private bool _deathSubscribed;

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

        if (!_deathSubscribed)
        {
            try
            {
                Player.OnPlayerDeadStatic += OnPlayerDeadStatic;
                _deathSubscribed = true;
            }
            catch { }
        }
    }

    private void OnPlayerDeadStatic(Player victim, IPlayer aggressor, DamageInfo damageInfo, EBodyPart bodyPart)
    {
        try
        {
            if (victim == null) return;
            Vector3 pos = Vector3.zero;
            try { pos = victim.Position; } catch { }
            string handsType = null;
            string heldItem = null;
            try
            {
                var hc = victim.HandsController;
                if (hc != null)
                {
                    handsType = hc.GetType().Name;
                    heldItem = hc.Item?.ShortName ?? hc.Item?.Name;
                }
            }
            catch { }

            string aggName = null;
            try { aggName = aggressor?.Profile?.Nickname; } catch { }

            var rec = new
            {
                timestamp_utc = DateTime.UtcNow.ToString("O"),
                frame = Time.frameCount,
                name = victim.Profile?.Nickname ?? victim.name,
                profile_id = victim.ProfileId,
                is_ai = victim.IsAI,
                role = victim.Profile?.Info?.Settings?.Role.ToString(),
                pos = new { x = Math.Round(pos.x, 2), y = Math.Round(pos.y, 2), z = Math.Round(pos.z, 2) },
                damage_type = damageInfo.DamageType.ToString(),
                body_part = bodyPart.ToString(),
                aggressor = aggName,
                hands_controller = handsType,
                held_item = heldItem
            };

            lock (_deathsLock)
            {
                if (_recentDeaths.Count >= MaxRecentDeaths) _recentDeaths.RemoveAt(0);
                _recentDeaths.Add(rec);
            }

            EventBus.Emit("bot_died", "bots", rec);
        }
        catch { }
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
        scalars.BotsDormant = 0;
        scalars.RagdollsActive = 0;
        scalars.AnimatorsActive = 0;

        // Global PhysicsExtensions 2 Hz vitals (zero allocation)
        try
        {
            scalars.PhysicsBodies = (short)Math.Min(short.MaxValue, PhysicsExtensions.UpdateController._rigidbodies?.Count ?? 0);
            scalars.PhysicsSimActive = (sbyte)(PhysicsExtensions.Simulation.CanRunSimulate ? 1 : 0);
        }
        catch
        {
            scalars.PhysicsBodies = 0;
            scalars.PhysicsSimActive = 0;
        }

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        if (inRaid != _wasInRaid)
        {
            lock (_deathsLock) _recentDeaths.Clear();
        }
        if (_wasInRaid && !inRaid && _aiPaused)
        {
            SetAiPaused(false);
            Plugin.Log?.LogInfo("[ODT-Telemetry] Automatically cleared PauseAI on raid exit.");
        }
        _wasInRaid = inRaid;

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
        var botSet = botsController?.Bots?._botOwners;
        bool hasBotsController = botsController != null && botSet != null && botSet.Count > 0;

        if (botsController != null)
        {
            BotSpawner spawner = botsController.BotSpawner;
            if (spawner != null)
            {
                int creatorLoading = spawner._botCreator?.BotsLoading ?? 0;
                scalars.BotsLoading = BotCreationData.ProfilesLoadingProcess + creatorLoading;
                int waitCount = spawner.SpawnDelaysService?.WaitCount ?? 0;
                scalars.BotsDelayed = creatorLoading + waitCount;
            }
        }

        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam)
        {
            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
        }

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        bool hasMainPlayer = mainPlayer != null;
        bool hasRefPos = hasCam || hasMainPlayer;
        Vector3 refPos = hasCam
            ? cam.transform.position
            : (hasMainPlayer ? mainPlayer.Position : Vector3.zero);

        if (!hasBotsController)
        {
            // FIKA peer-client fallback: remote bots/players exist as IPlayer (ObservedPlayerView) in GameWorld.RegisteredPlayers.
            var registered = gw != null ? gw.RegisteredPlayers : null;
            if (registered == null || registered.Count == 0)
            {
                EmitBotLoadBreadcrumbs(scalars.BotsLoading, scalars.BotsDelayed, 0);
                return;
            }

            int obsAlive = 0;
            int obsVisible = 0;
            int obs30 = 0;
            int obs80 = 0;
            for (int i = 0; i < registered.Count; i++)
            {
                IPlayer ip = registered[i];
                if (ip == null || (ip is UnityEngine.Object uo && uo == null)) continue;
                if (ReferenceEquals(ip, mainPlayer)) continue;
                bool isYourPlayer = false;
                try { isYourPlayer = ip.IsYourPlayer; }
                catch { continue; }
                if (isYourPlayer) continue;

                bool isAlive = true;
                try
                {
                    var hc = ip.HealthController;
                    if (hc != null) isAlive = hc.IsAlive;
                }
                catch { continue; }
                if (!isAlive) continue;

                Vector3 pos;
                try { pos = ip.Position; }
                catch { continue; }

                obsAlive++;
                if (hasRefPos)
                {
                    float sqrDist = (pos - refPos).sqrMagnitude;
                    if (sqrDist <= 900f) obs30++;
                    if (sqrDist <= 6400f) obs80++;
                }

                bool vis = false;
                try { vis = ip.IsVisibleToCamera; } catch { }
                if (!vis && hasCam)
                {
                    vis = GeometryUtility.TestPlanesAABB(
                        _frustumPlanes,
                        new Bounds(pos + new Vector3(0f, 0.9f, 0f), new Vector3(0.8f, 1.8f, 0.8f)));
                }
                if (vis) obsVisible++;
            }

            scalars.BotsAlive = obsAlive;
            scalars.BotsActive = obsAlive;
            scalars.BotsVisible = obsVisible;
            scalars.BotsWithin30m = obs30;
            scalars.BotsWithin80m = obs80;
            EmitBotLoadBreadcrumbs(scalars.BotsLoading, scalars.BotsDelayed, obsAlive);
            return;
        }

        int alive = 0;
        int active = 0;
        int combat = 0;
        int visible = 0;
        int within30 = 0;
        int within80 = 0;
        int animActive = 0;
        int dormant = 0;

        foreach (BotOwner bot in botSet)
        {
            if (bot == null) continue;
            Player player = bot.GetPlayer;
            if (player == null) continue;
            var health = player.HealthController;
            if (bot.IsDead || health == null || !health.IsAlive) continue;

            alive++;

            if (ReflectionBridge.IsOrbitBotDormant(bot.ProfileId ?? player.ProfileId))
            {
                dormant++;
            }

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
        scalars.BotsDormant = (short)Math.Min(short.MaxValue, dormant);
        scalars.AnimatorsActive = animActive;

        EmitBotLoadBreadcrumbs(scalars.BotsLoading, scalars.BotsDelayed, alive);
    }

    private void EmitBotLoadBreadcrumbs(int loading, int delayed, int alive)
    {
        if (loading > 0)
        {
            if (_prevBotsLoading <= 0)
            {
                _botLoadStartQpc = QpcClock.Now();
                _peakBotsLoading = loading;
                EventBus.Emit("bot_load_start", "bots", new
                {
                    loading,
                    delayed,
                    bots_alive = alive
                });
            }
            else if (loading > _peakBotsLoading)
            {
                _peakBotsLoading = loading;
            }
        }
        else if (_prevBotsLoading > 0)
        {
            double durMs = _botLoadStartQpc > 0
                ? Math.Round((QpcClock.Now() - _botLoadStartQpc) * 1000.0 / QpcClock.Frequency, 1)
                : 0.0;
            EventBus.Emit("bot_load_end", "bots", new
            {
                duration_ms = durMs,
                peak_loading = _peakBotsLoading,
                delayed,
                bots_alive = alive
            });
            _botLoadStartQpc = 0;
            _peakBotsLoading = 0;
        }
        _prevBotsLoading = loading;
    }

    internal void ClearRemoteOverrides()
    {
        if (_aiPaused)
        {
            SetAiPaused(false);
        }
    }

    public void OnShutdown()
    {
        if (_deathSubscribed)
        {
            try { Player.OnPlayerDeadStatic -= OnPlayerDeadStatic; } catch { }
            _deathSubscribed = false;
        }
        _wasInRaid = false;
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
        return new { ai_paused = _aiPaused, paused_targets = _pausedTargets };
    }

    private object ActionClearBots(JObject body)
    {
        BotsController botsController = GetBotsController();
        if (botsController == null || botsController.Bots == null)
        {
            return new { cleared = 0, failed = 0, active_remaining = 0, note = "No active BotsController" };
        }

        var snapshot = new List<BotOwner>();
        var seen = new HashSet<BotOwner>();
        foreach (var b in botsController.Bots.BotOwners)
        {
            if (b != null && seen.Add(b)) snapshot.Add(b);
        }

        var queued = botsController.Bots._botsToAdd;
        var queuedSet = new HashSet<BotOwner>();
        if (queued != null && queued.Count > 0)
        {
            for (int i = 0; i < queued.Count; i++)
            {
                var b = queued[i];
                if (b != null)
                {
                    queuedSet.Add(b);
                    if (seen.Add(b))
                    {
                        snapshot.Add(b);
                    }
                }
            }
        }

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        IBotGame botGame = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance : null;
        if (botGame is UnityEngine.Object botGameObj && botGameObj == null) botGame = null;

        int cleared = 0;
        int queuedCleared = 0;
        int failed = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            BotOwner bot = snapshot[i];
            if (bot == null) continue;
            try
            {
                Player player = bot.GetPlayer;
                bool wasAlreadyDead = bot.IsDead;

                // Unregister BEFORE RemoveFromMap / BotDespawn so ReturnToPool / DestroyImmediate
                // cannot turn player into a Unity fake-null and leave a destroyed Player registered.
                if (gw != null && player != null && gw.RegisteredPlayers != null && gw.RegisteredPlayers.Contains(player))
                {
                    gw.UnregisterPlayer(player);
                }

                if (bot.LeaveData != null && bot.BotsGroup != null && bot.BotsGroup.BotGame != null)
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

                // BotSpawner.BotDied skips Bots.Remove(bot) when bot.IsDead was already set.
                if (wasAlreadyDead || (botsController.Bots._botOwners != null && botsController.Bots._botOwners.Contains(bot)))
                {
                    if (bot.BotsGroup != null)
                    {
                        botsController.Bots.Remove(bot);
                    }
                    else
                    {
                        botsController.Bots._botOwners?.Remove(bot);
                    }
                }

                if (queuedSet.Contains(bot))
                {
                    queued?.Remove(bot);
                    queuedCleared++;
                }

                cleared++;
            }
            catch (Exception ex)
            {
                failed++;
                int botId = -1;
                try { if (bot != null) botId = bot.Id; } catch { }
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to clear bot {botId}: {ex.Message}");
            }
        }

        int remaining = botsController.Bots.Count + (botsController.Bots._botsToAdd?.Count ?? 0);
        EventBus.Emit("bots_clear", "bots", new { cleared, queued_cleared = queuedCleared, failed, active_remaining = remaining });
        return new { cleared, queued_cleared = queuedCleared, failed, active_remaining = remaining };
    }

    private object ActionSpawnBots(JObject body)
    {
        BotsController botsController = GetBotsController();
        BotSpawner spawner = botsController?.BotSpawner;
        if (spawner == null)
        {
            throw new InvalidOperationException("BotSpawner is unavailable (not in raid).");
        }
        if (spawner._botCreator == null || !spawner._botCreator.StartProfilesLoaded)
        {
            throw new InvalidOperationException("BotSpawner start profiles are not loaded yet (StartProfilesLoaded is false).");
        }
        var openZones = spawner._openedZones;
        if (openZones == null || openZones.Length == 0 || !openZones.Any(z => z != null))
        {
            throw new InvalidOperationException("BotSpawner has no open spawn zones available.");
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

        string warning = null;
        if (role == WildSpawnType.marksman || role == WildSpawnType.followerGluharSnipe || role == WildSpawnType.bossBoarSniper)
        {
            warning = $"Role '{role}' is sniper-oriented, but BotSpawner.SpawnBotByTypeForce selects zones with canBeSnipe: false; spawn may be delayed or rejected.";
            Plugin.Log?.LogWarning($"[ODT-Telemetry] {warning}");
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

        EventBus.Emit("bots_spawn", "bots", new { count, role = role.ToString(), difficulty = difficulty.ToString(), warning });
        return new
        {
            status = "spawning",
            requested = count,
            role = role.ToString(),
            difficulty = difficulty.ToString(),
            warning
        };
    }

    // --- Snapshot ---

    private object SnapshotBots(Dictionary<string, string> query)
    {
        BotsController botsController = GetBotsController();
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        var botSetCheck = botsController?.Bots?._botOwners;
        if (botsController == null || botSetCheck == null || botSetCheck.Count == 0)
        {
            var registered = gw != null ? gw.RegisteredPlayers : null;
            if (registered != null && registered.Count > 0)
            {
                Player localPlayer = gw != null ? gw.MainPlayer : null;
                bool hasRemotePlayer = false;
                if (botsController != null)
                {
                    for (int i = 0; i < registered.Count; i++)
                    {
                        IPlayer ip = registered[i];
                        if (ip == null || (ip is UnityEngine.Object uo && uo == null)) continue;
                        if (ReferenceEquals(ip, localPlayer)) continue;
                        try
                        {
                            if (!ip.IsYourPlayer)
                            {
                                hasRemotePlayer = true;
                                break;
                            }
                        }
                        catch { }
                    }
                }

                if (botsController == null || hasRemotePlayer)
                {
                    return BuildObservedPlayersSnapshot(gw, registered, botsController != null);
                }
            }

            if (botsController == null)
            {
                return new
                {
                    available = false,
                    source = "none",
                    ai_paused = _aiPaused,
                    bigbrain_summary = ReflectionBridge.GetBigBrainSummary(),
                    bots = Array.Empty<object>()
                };
            }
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

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        bool hasMainPlayer = mainPlayer != null;
        bool hasRefPos = hasCam || hasMainPlayer;
        Vector3 refPos = hasCam
            ? cam.transform.position
            : (hasMainPlayer ? mainPlayer.Position : Vector3.zero);

        var rows = new List<object>();
        var anomalies = new List<string>();
        int aliveCount = 0;
        int activeCount = 0;
        int dormantCount = 0;
        int combatCount = 0;
        int visibleCount = 0;
        int stuckDeadCount = 0;
        int staleVisionCount = 0;

        var botSet = botsController.Bots?._botOwners;
        if (botSet != null)
        {
            foreach (BotOwner bot in botSet)
            {
                if (bot == null) continue;
                Player player = bot.GetPlayer;
                bool hasPlayer = player != null;
                bool? healthIsAlive = hasPlayer && player.HealthController != null ? (bool?)player.HealthController.IsAlive : null;
                bool isAlive = !bot.IsDead && healthIsAlive == true;
                bool isStuckDead = !bot.IsDead && healthIsAlive == false;
                if (isAlive) aliveCount++;
                if (isStuckDead) stuckDeadCount++;

                string profileId = bot.ProfileId ?? (hasPlayer ? player.ProfileId : null);
                bool isDormant = isAlive && ReflectionBridge.IsOrbitBotDormant(profileId);
                if (isDormant) dormantCount++;

                bool isActive = isAlive && !isDormant && bot.BotState == EBotState.Active &&
                    (bot.StandBy == null || bot.StandBy.StandByType != BotStandByType.paused);
                if (isActive) activeCount++;

                bool hasEnemy = bot.Memory != null && bot.Memory.HaveEnemy;
                if (isAlive && hasEnemy) combatCount++;

                double? lookSensorHeadDriftM = null;
                if (isActive && bot.LookSensor != null && bot.MyHead != null)
                {
                    try
                    {
                        Vector3 hp = bot.LookSensor.HeadPoint;
                        Vector3 actualHead = bot.MyHead.position;
                        float drift = Vector3.Distance(hp, actualHead);
                        lookSensorHeadDriftM = Math.Round(drift, 2);
                        if (drift > 3.0f || (hp == Vector3.zero && actualHead.sqrMagnitude > 1.0f))
                            staleVisionCount++;
                    }
                    catch { }
                }

                Vector3 pos = hasPlayer ? player.Position : Vector3.zero;
                float dist = hasRefPos && hasPlayer ? Vector3.Distance(pos, refPos) : -1f;
                bool inFrustum = false;
                bool rendererVisible = false;
                bool isVisible = hasPlayer && CheckBotVisible(player, pos, hasCam, out inFrustum, out rendererVisible);
                if (isAlive && isVisible) visibleCount++;

                var profile = hasPlayer ? player.Profile : null;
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

                IAnimator bodyAnim = hasPlayer ? GetSafeBodyAnimator(player) : null;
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

                bool hasCorpse = hasPlayer && player.Corpse != null;
                bool? ragdollDone = hasCorpse && player.Corpse.Ragdoll != null ? (bool?)player.Corpse.Ragdoll._isPhysicsDone : null;
                string lastAggressor = null;
                try { if (hasPlayer) lastAggressor = player.LastAggressor?.Profile?.Nickname; } catch { }

                rows.Add(new
                {
                    id = bot.Id,
                    profile_id = profileId,
                    name = profile?.Nickname ?? bot.name,
                    role = settings?.Role.ToString(),
                    difficulty = settings?.BotDifficulty.ToString(),
                    side = info?.Side.ToString(),
                    alive = isAlive,
                    bot_is_dead = bot.IsDead,
                    health_is_alive = healthIsAlive,
                    stuck_dead = isStuckDead,
                    dormant = isDormant,
                    look_sensor_head_drift_m = lookSensorHeadDriftM,
                    has_corpse = hasCorpse,
                    ragdoll_physics_done = ragdollDone,
                    state = bot.BotState.ToString(),
                    standby = bot.StandBy?.StandByType.ToString(),
                    brain = brainName,
                    active_layer = activeLayer,
                    last_decision = lastDecision,
                    has_enemy = hasEnemy,
                    pos = hasPlayer ? new { x = Math.Round(pos.x, 2), y = Math.Round(pos.y, 2), z = Math.Round(pos.z, 2) } : null,
                    distance_m = dist >= 0f ? Math.Round(dist, 2) : -1.0,
                    in_frustum = inFrustum,
                    renderer_visible = rendererVisible,
                    update_queue = hasPlayer ? player.UpdateQueue.ToString() : null,
                    enabled_animators = hasPlayer ? player.EnabledAnimators.ToString() : null,
                    animator_enabled = animEnabled,
                    animator_culling_mode = animCullMode,
                    last_damage_type = hasPlayer ? player.LastDamageType.ToString() : null,
                    last_damaged_body_part = hasPlayer ? player.LastDamagedBodyPart.ToString() : null,
                    last_aggressor = lastAggressor,
                    sain = ReflectionBridge.GetSainBotInfo(profileId)
                });
            }
        }

        if (staleVisionCount >= 2 || (ReflectionBridge.HasSainLoaded && activeCount >= 2 && staleVisionCount >= activeCount / 2))
        {
            anomalies.Add(ReflectionBridge.HasSainLoaded
                ? $"SAIN_VISION_COROUTINE_DEAD:stale={staleVisionCount}/{activeCount}"
                : $"STALE_BOT_LOOK_SENSOR:stale={staleVisionCount}/{activeCount}");
        }

        int ragdollsActive = 0;
        var activeRagdolls = new List<object>();
        var deadWithoutCorpse = new List<object>();
        if (gw != null && gw._allPlayersEverExisted != null)
        {
            foreach (var kv in gw._allPlayersEverExisted)
            {
                Player p = kv.Value;
                if (p == null) continue;
                var corpse = p.Corpse;
                if (corpse != null && corpse.HasRagdoll && corpse.Ragdoll != null && !corpse.Ragdoll._isPhysicsDone)
                {
                    ragdollsActive++;
                    try
                    {
                        var rd = corpse.Ragdoll;
                        Vector3 pPos = corpse.transform.position;
                        float distM = hasRefPos ? Vector3.Distance(pPos, refPos) : -1f;
                        string handsCtrl = p.HandsController?.GetType().Name;
                        string heldItem = p.HandsController?.Item?.ShortName ?? p.HandsController?.Item?.Name;
                        bool? armsAnimEnabled = null;
                        try
                        {
                            if (p._animators != null && p._animators.Length > 1 && p._animators[1] != null)
                                armsAnimEnabled = p._animators[1].enabled;
                        }
                        catch { }

                        float maxAngVel = 0f;
                        Vector3 pelvisPos = pPos;
                        if (rd._rigidbodySpawners != null)
                        {
                            for (int ri = 0; ri < rd._rigidbodySpawners.Length; ri++)
                            {
                                var rb = rd._rigidbodySpawners[ri]?.Rigidbody;
                                if (rb == null) continue;
                                if (ri == 0) pelvisPos = rb.position;
                                float av = rb.angularVelocity.magnitude;
                                if (av > maxAngVel) maxAngVel = av;
                            }
                        }

                        Rigidbody wrb = rd._weaponRigidbody;
                        object weaponRbPos = null;
                        double? weaponToPelvisM = null;
                        if (wrb != null)
                        {
                            Vector3 wp = wrb.position;
                            weaponRbPos = new { x = Math.Round(wp.x, 2), y = Math.Round(wp.y, 2), z = Math.Round(wp.z, 2) };
                            weaponToPelvisM = Math.Round(Vector3.Distance(wp, pelvisPos), 2);
                            float wav = wrb.angularVelocity.magnitude;
                            if (wav > maxAngVel) maxAngVel = wav;
                        }
                        string weaponJointType = rd._weaponJoint != null ? rd._weaponJoint.GetType().Name : null;
                        string agg = null;
                        try { agg = p.LastAggressor?.Profile?.Nickname; } catch { }

                        if (maxAngVel > 15.0f || (weaponToPelvisM.HasValue && weaponToPelvisM.Value > 2.5))
                        {
                            anomalies.Add($"ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON:{p.Profile?.Nickname ?? p.name}(angVel={maxAngVel:F1},wDist={weaponToPelvisM ?? 0:F1}m)");
                        }

                        activeRagdolls.Add(new
                        {
                            name = p.Profile?.Nickname ?? p.name,
                            profile_id = p.ProfileId,
                            role = p.Profile?.Info?.Settings?.Role.ToString(),
                            pos = new { x = Math.Round(pPos.x, 2), y = Math.Round(pPos.y, 2), z = Math.Round(pPos.z, 2) },
                            distance_m = distM >= 0f ? Math.Round(distM, 2) : -1.0,
                            hands_controller = handsCtrl,
                            held_item = heldItem,
                            arms_animator_enabled = armsAnimEnabled,
                            weapon_rb_pos = weaponRbPos,
                            weapon_joint_type = weaponJointType,
                            weapon_to_pelvis_dist_m = weaponToPelvisM,
                            max_angular_vel = Math.Round(maxAngVel, 2),
                            last_aggressor = agg
                        });
                    }
                    catch { }
                }
                else if (corpse == null && p.HealthController != null && !p.HealthController.IsAlive)
                {
                    Vector3 pPos = p.Position;
                    string agg = null;
                    try { agg = p.LastAggressor?.Profile?.Nickname; } catch { }
                    deadWithoutCorpse.Add(new
                    {
                        game_object = p.name,
                        profile_id = p.ProfileId,
                        name = p.Profile?.Nickname,
                        role = p.Profile?.Info?.Settings?.Role.ToString(),
                        pos = new { x = Math.Round(pPos.x, 2), y = Math.Round(pPos.y, 2), z = Math.Round(pPos.z, 2) },
                        layer = p.gameObject.layer,
                        enabled_animators = p.EnabledAnimators.ToString(),
                        last_damage_type = p.LastDamageType.ToString(),
                        last_damaged_body_part = p.LastDamagedBodyPart.ToString(),
                        last_aggressor = agg
                    });
                }
            }
        }

        object[] recentDeathsCopy;
        lock (_deathsLock) recentDeathsCopy = _recentDeaths.ToArray();

        return new
        {
            available = true,
            source = "bots_controller",
            anomaly_count = anomalies.Count,
            anomalies,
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
                dormant = dormantCount,
                combat = combatCount,
                visible = visibleCount,
                stuck_dead = stuckDeadCount,
                stale_vision = staleVisionCount,
                dead_without_corpse = deadWithoutCorpse.Count,
                ragdolls_active = ragdollsActive
            },
            active_ragdolls = activeRagdolls,
            recent_deaths = recentDeathsCopy,
            dead_without_corpse = deadWithoutCorpse,
            bots = rows
        };
    }

    private object BuildObservedPlayersSnapshot(GameWorld gw, List<IPlayer> registered, bool hasEmptyBotsController)
    {
        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam)
        {
            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
        }

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        bool hasRefPos = hasCam || mainPlayer != null;
        Vector3 refPos = hasCam
            ? cam.transform.position
            : (mainPlayer != null ? mainPlayer.Position : Vector3.zero);

        var rows = new List<object>();
        int aliveCount = 0;
        int visibleCount = 0;
        int aiCount = 0;
        int humanPeerCount = 0;

        for (int i = 0; i < registered.Count; i++)
        {
            IPlayer ip = registered[i];
            if (ip == null || (ip is UnityEngine.Object uo && uo == null)) continue;
            if (ReferenceEquals(ip, mainPlayer)) continue;
            bool isYourPlayer = false;
            try { isYourPlayer = ip.IsYourPlayer; }
            catch { continue; }
            if (isYourPlayer) continue;

            bool isAlive = true;
            try
            {
                var hc = ip.HealthController;
                if (hc != null) isAlive = hc.IsAlive;
            }
            catch { }

            if (isAlive) aliveCount++;
            bool isAi = false;
            try { isAi = ip.IsAI; } catch { }
            if (isAi) aiCount++;
            else humanPeerCount++;

            Vector3 pos = Vector3.zero;
            try { pos = ip.Position; } catch { }
            float dist = hasRefPos ? Vector3.Distance(pos, refPos) : -1f;

            bool inFrustum = hasCam && GeometryUtility.TestPlanesAABB(
                _frustumPlanes,
                new Bounds(pos + new Vector3(0f, 0.9f, 0f), new Vector3(0.8f, 1.8f, 0.8f)));
            bool visToCam = false;
            try { visToCam = ip.IsVisibleToCamera; } catch { }
            if (isAlive && (visToCam || inFrustum)) visibleCount++;

            string nick = null;
            string role = null;
            try
            {
                nick = (ip as EFT.NextObservedPlayer.ObservedPlayerView)?.NickName;
            }
            catch { }
            try
            {
                if (string.IsNullOrEmpty(nick)) nick = ip.Profile?.Nickname;
                role = ip.Profile?.Info?.Settings?.Role.ToString();
            }
            catch { }

            int ipId = -1;
            string ipProfileId = null;
            string ipSide = null;
            try { ipId = ip.Id; } catch { }
            try { ipProfileId = ip.ProfileId; } catch { }
            try { ipSide = ip.Side.ToString(); } catch { }

            rows.Add(new
            {
                id = ipId,
                profile_id = ipProfileId,
                name = !string.IsNullOrEmpty(nick) ? nick : ip.GetType().Name,
                player_type = ip.GetType().Name,
                is_ai = isAi,
                role,
                side = ipSide,
                alive = isAlive,
                pos = new { x = Math.Round(pos.x, 2), y = Math.Round(pos.y, 2), z = Math.Round(pos.z, 2) },
                distance_m = dist >= 0f ? Math.Round(dist, 2) : -1.0,
                in_frustum = inFrustum,
                is_visible_to_camera = visToCam
            });
        }

        return new
        {
            available = true,
            source = "fika_observed",
            has_empty_bots_controller = hasEmptyBotsController,
            spawner = new
            {
                ai_paused = _aiPaused,
                bigbrain_summary = ReflectionBridge.GetBigBrainSummary()
            },
            counts = new
            {
                total_listed = rows.Count,
                alive = aliveCount,
                active = aliveCount,
                ai_count = aiCount,
                human_peer_count = humanPeerCount,
                combat = 0,
                visible = visibleCount,
                stuck_dead = 0,
                dead_without_corpse = 0,
                ragdolls_active = 0
            },
            dead_without_corpse = Array.Empty<object>(),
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

        // Verified against installed SAIN.dll, DrakiaXYZ-BigBrain.dll, and ORBIT.dll.
        var dynamicQueries = new (string Asm, string TypeSubstr, string Method)[]
        {
            ("SAIN", "BotManagerComponent", "ManualUpdate"),
            ("SAIN", "BotComponent", "ManualUpdate"),
            ("SAIN", "SAINEnemyController", "ManualUpdate"),
            ("SAIN", "SAINVisionClass", "ManualUpdate"),
            ("SAIN", "SAINMoverClass", "ManualUpdate"),
            ("SAIN", "SAINDecisionClass", "ManualUpdate"),
            ("BigBrain", "CustomLogicWrapper", "UpdateNodeByBrain"),
            ("BigBrain", "CustomLayer", "GetNextAction"),
            ("ORBIT", "OrbitManager", "Update"),
            ("ORBIT", "Orbit.Systems.", "Update"),
            ("ORBIT", "Orbit.Systems.", "ManualUpdate"),
            ("SAIN", "SAIN.Components.", "ManualUpdate"),
            ("SAIN", "SAIN.Components.", "Update")
        };

        var seenDynamic = new HashSet<MethodBase>();
        int addedDynamic = 0;
        const int MaxDynamicTargets = 28;

        for (int q = 0; q < dynamicQueries.Length && addedDynamic < MaxDynamicTargets; q++)
        {
            var (asmSub, typeSub, methodName) = dynamicQueries[q];
            var found = ReflectionBridge.FindMethodsByTypePattern(asmSub, typeSub, methodName);
            for (int i = 0; i < found.Count && addedDynamic < MaxDynamicTargets; i++)
            {
                var m = found[i];
                if (m?.DeclaringType == null || !seenDynamic.Add(m)) continue;

                int ilSize = 0;
                try { ilSize = m.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; }
                catch { ilSize = 0; }
                if (ilSize < MinDynamicMethodIlBytes) continue;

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
            MaxStackWalks = 4000,
            Targets = targets
        };
    }

    private ProbeSpec BuildPhysicsCastsProbe()
    {
        string physAsm = typeof(Physics).Assembly.GetName().Name;
        string physType = typeof(Physics).FullName;
        string cmdAsm = typeof(RaycastCommand).Assembly.GetName().Name;
        string cmdType = typeof(RaycastCommand).FullName;

        Type v3 = typeof(Vector3);
        Type quat = typeof(Quaternion);
        Type ray = typeof(Ray);
        Type f32 = typeof(float);
        Type i32 = typeof(int);
        Type qti = typeof(QueryTriggerInteraction);
        Type hitRef = typeof(RaycastHit).MakeByRefType();
        Type hitArr = typeof(RaycastHit[]);
        Type colArr = typeof(Collider[]);
        Type cmdNativeArr = typeof(NativeArray<RaycastCommand>);
        Type hitNativeArr = typeof(NativeArray<RaycastHit>);
        Type jobHandle = typeof(JobHandle);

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
        // - 8 non-forwarding Physics.RaycastNonAlloc leaf overloads (each calls defaultPhysicsScene.Raycast directly).
        // - 2 terminal Linecast overloads (all shorter Linecast overloads forward into them).
        // - 1 terminal SphereCast overload & 1 terminal SphereCastNonAlloc overload (all shorter/Ray overloads forward into them).
        // - 1 terminal OverlapSphere overload, 1 terminal OverlapSphereNonAlloc overload, and 1 terminal OverlapBoxNonAlloc overload.
        // - 1 terminal RaycastCommand.ScheduleBatch overload (the 4-arg overload forwards into the 5-arg overload).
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

            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(ray,hits,dist,mask,qti)", ray, hitArr, f32, i32, qti),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(ray,hits,dist,mask)", ray, hitArr, f32, i32),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(ray,hits,dist)", ray, hitArr, f32),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(ray,hits)", ray, hitArr),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(v3,dir,hits,dist,mask,qti)", v3, v3, hitArr, f32, i32, qti),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(v3,dir,hits,dist,mask)", v3, v3, hitArr, f32, i32),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(v3,dir,hits,dist)", v3, v3, hitArr, f32),
            Spec(nameof(Physics.RaycastNonAlloc), "Physics.RaycastNonAlloc(v3,dir,hits)", v3, v3, hitArr),

            Spec(nameof(Physics.Linecast), "Physics.Linecast(bool)", v3, v3, i32, qti),
            Spec(nameof(Physics.Linecast), "Physics.Linecast(hit)", v3, v3, hitRef, i32, qti),

            Spec(nameof(Physics.SphereCast), "Physics.SphereCast", v3, f32, v3, hitRef, f32, i32, qti),
            Spec(nameof(Physics.SphereCastNonAlloc), "Physics.SphereCastNonAlloc", v3, f32, v3, hitArr, f32, i32, qti),
            Spec(nameof(Physics.OverlapSphere), "Physics.OverlapSphere", v3, f32, i32, qti),
            Spec(nameof(Physics.OverlapSphereNonAlloc), "Physics.OverlapSphereNonAlloc", v3, f32, colArr, i32, qti),
            Spec(nameof(Physics.OverlapBoxNonAlloc), "Physics.OverlapBoxNonAlloc", v3, v3, colArr, quat, i32, qti),

            new()
            {
                Assembly = cmdAsm,
                Type = cmdType,
                Method = nameof(RaycastCommand.ScheduleBatch),
                Label = "RaycastCommand.ScheduleBatch",
                ParameterTypes = new[]
                {
                    cmdNativeArr.AssemblyQualifiedName,
                    hitNativeArr.AssemblyQualifiedName,
                    i32.AssemblyQualifiedName,
                    i32.AssemblyQualifiedName,
                    jobHandle.AssemblyQualifiedName
                }
            }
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
    {
        if (!Singleton<IBotGame>.Instantiated) return null;
        IBotGame botGame = Singleton<IBotGame>.Instance;
        if (botGame == null || (botGame is UnityEngine.Object uo && uo == null)) return null;
        return botGame.BotsController;
    }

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
                    var lod = lods[i];
                    if (lod == null) continue;
                    var smr = lod.SkinnedMeshRenderer;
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
                _pauseHarmony = h;
                var patched = new List<string>(8);
                try
                {
                    var prefix = new HarmonyMethod(typeof(BotsDomain), nameof(PauseAiPrefix));
                    var updateManual = AccessTools.Method(typeof(BotOwner), nameof(BotOwner.UpdateManual));
                    var fixedUpdate = AccessTools.Method(typeof(BotOwner), nameof(BotOwner.FixedUpdate));
                    var coreUpdate = AccessTools.Method(typeof(AICoreController), nameof(AICoreController.Update));

                    if (updateManual != null) { h.Patch(updateManual, prefix: prefix); patched.Add("BotOwner.UpdateManual"); }
                    if (fixedUpdate != null) { h.Patch(fixedUpdate, prefix: prefix); patched.Add("BotOwner.FixedUpdate"); }
                    if (coreUpdate != null) { h.Patch(coreUpdate, prefix: prefix); patched.Add("AICoreController.Update"); }

                    // Optional third-party AI frameworks (SAIN + ORBIT): non-fatal reflection lookup
                    // so PauseAI truly freezes AI ticks when SAIN or ORBIT are installed.
                    bool patchedSainWorld = TryPatchOptionalPauseTarget(
                        h, prefix, "SAIN.Components.GameWorldComponent", "WorldTick", new[] { typeof(float) },
                        "SAIN.GameWorldComponent.WorldTick", patched);
                    if (!patchedSainWorld)
                    {
                        TryPatchOptionalPauseTarget(
                            h, prefix, "SAIN.Components.BotManagerComponent", "ManualUpdate", new[] { typeof(float), typeof(float) },
                            "SAIN.BotManagerComponent.ManualUpdate", patched);
                    }
                    TryPatchOptionalPauseTarget(
                        h, prefix, "SAIN.Components.CoverFinderComponent", "Update", Type.EmptyTypes,
                        "SAIN.CoverFinderComponent.Update", patched);
                    TryPatchOptionalPauseTarget(
                        h, prefix, "Orbit.Core.OrbitManager", "Update", Type.EmptyTypes,
                        "ORBIT.OrbitManager.Update", patched);
                    TryPatchOptionalPauseTarget(
                        h, prefix, "Orbit.Looting.OrbitLootHandler", "Update", Type.EmptyTypes,
                        "ORBIT.OrbitLootHandler.Update", patched);
                }
                catch (Exception ex)
                {
                    _pauseHarmony = null;
                    _pausedTargets = Array.Empty<string>();
                    try { h.UnpatchSelf(); } catch { }
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] PauseAI patch failed: {ex.Message}");
                    throw;
                }
                _pausedTargets = patched.ToArray();
            }
            _aiPaused = true;
        }
        else
        {
            _aiPaused = false;
            _pausedTargets = Array.Empty<string>();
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

        EventBus.Emit("bots_pause_ai", "bots", new { paused = _aiPaused, paused_targets = _pausedTargets });
    }

    private static bool TryPatchOptionalPauseTarget(
        Harmony harmony,
        HarmonyMethod prefix,
        string typeName,
        string methodName,
        Type[] paramTypes,
        string label,
        List<string> patched)
    {
        try
        {
            Type t = AccessTools.TypeByName(typeName);
            if (t == null) return false;
            MethodInfo m = AccessTools.Method(t, methodName, paramTypes);
            if (m == null) return false;
            harmony.Patch(m, prefix: prefix);
            patched.Add(label);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Optional PauseAI target '{label}' skipped: {ex.Message}");
            return false;
        }
    }

    private static bool PauseAiPrefix() => !_aiPaused;
}
