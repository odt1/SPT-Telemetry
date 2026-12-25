using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.CameraControl;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using OdtTelemetry.Core;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace OdtTelemetry.Domains;

internal sealed class BotsDomain : ITelemetryDomain, IMutatorHandler
{
    private static volatile bool _aiPaused;
    private static BotOwnerUpdateManualPausePatch _updateManualPatch;
    private static BotOwnerFixedUpdatePausePatch _fixedUpdatePatch;
    private static AiCoreControllerUpdatePausePatch _aiCorePatch;
    private static string[] _pausedTargets = Array.Empty<string>();

    private bool _wasInRaid;
    private int _prevBotsLoading;
    private int _peakBotsLoading;
    private long _botLoadStartQpc;

    private Il2CppStructArray<Plane> _frustumPlanes;
    private Il2CppStructArray<Plane> EnsureFrustumPlanes() => _frustumPlanes ??= new Il2CppStructArray<Plane>(6);
    private readonly object _deathsLock = new();
    private readonly List<object> _recentDeaths = new(16);
    private const int MaxRecentDeaths = 16;
    private bool _deathSubscribed;

    public string Name => "bots";
    public string Prefix => "eft:Bots.";
    public string Description => "Bot AI controls (eft:Bots.PauseAI via ModulePatch)";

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
                    handsType = RenderStackDomain.GetIl2CppRuntimeClassName(hc) ?? hc.GetType().Name;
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
                is_ai = IsPlayerAiOrFikaObservedAi(victim),
                role = victim.Profile?.Info?.Settings?.Role.ToString(),
                pos = new { x = Math.Round(pos.x, 2), y = Math.Round(pos.y, 2), z = Math.Round(pos.z, 2) },
                damage_type = damageInfo != null ? damageInfo.DamageType.ToString() : "Unknown",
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

        if (gw != null && gw._allPlayersEverExistedByProfileId != null)
        {
            int ragdolls = 0;
            foreach (var kv in gw._allPlayersEverExistedByProfileId)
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
        var botSet = botsController?.Bots?._internalStorage;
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
            GeometryUtility.CalculateFrustumPlanes(cam, EnsureFrustumPlanes());
        }

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        IntPtr mainPlayerPtr = mainPlayer != null ? mainPlayer.Pointer : IntPtr.Zero;
        bool hasMainPlayer = mainPlayer != null;
        bool hasRefPos = hasCam || hasMainPlayer;
        Vector3 refPos = hasCam ? cam.transform.position : (hasMainPlayer ? mainPlayer.Position : Vector3.zero);

        if (!hasBotsController)
        {
            // Peer-client fallback: remote players/bots exist as IPlayer (ObservedPlayerView) in RegisteredPlayers.
            var registered = gw != null ? gw.RegisteredPlayers : null;
            if (registered == null || registered.Count == 0)
            {
                EmitBotLoadBreadcrumbs(scalars.BotsLoading, scalars.BotsDelayed, 0);
                return;
            }

            int obsAlive = 0, obsVisible = 0, obs30 = 0, obs80 = 0;
            for (int i = 0; i < registered.Count; i++)
            {
                IPlayer ip = registered[i];
                if (ip == null) continue;
                var uo = ip.TryCast<UnityEngine.Object>();
                if (uo != null && !uo) continue;
                var ipBase = ip as Il2CppObjectBase;
                if (mainPlayerPtr != IntPtr.Zero && ipBase != null && ipBase.Pointer == mainPlayerPtr) continue;

                bool isYourPlayer;
                try { isYourPlayer = ip.IsYourPlayer; } catch { continue; }
                if (isYourPlayer) continue;

                // On FIKA Coop clients, exclude human teammates from bot counters while accurately
                // recognizing FikaPlayer.IsObservedAI bots whose native EFT Player.IsAI is false.
                if (!IsObservedAiOrBot(ip)) continue;

                bool isAlive = true;
                try { if (ip.HealthController != null) isAlive = ip.HealthController.IsAlive; } catch { continue; }
                if (!isAlive) continue;

                Vector3 pos;
                try { pos = ip.Position; } catch { continue; }

                obsAlive++;
                if (hasRefPos)
                {
                    float dx = pos.x - refPos.x;
                    float dy = pos.y - refPos.y;
                    float dz = pos.z - refPos.z;
                    float sqrDist = dx * dx + dy * dy + dz * dz;
                    if (sqrDist <= 900f) obs30++;
                    if (sqrDist <= 6400f) obs80++;
                }

                bool vis = false;
                try { vis = ip.IsVisibleToCamera; } catch { }
                if (!vis && hasCam)
                {
                    vis = GeometryUtility.TestPlanesAABB(
                        EnsureFrustumPlanes(),
                        new Bounds(new Vector3 { x = pos.x, y = pos.y + 0.9f, z = pos.z }, new Vector3 { x = 0.8f, y = 1.8f, z = 0.8f }));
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

        int alive = 0, active = 0, combat = 0, visible = 0, within30 = 0, within80 = 0, animActive = 0;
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
            if (bot.Memory != null && bot.Memory.HaveEnemy) combat++;

            Vector3 pos = player.Position;
            if (hasRefPos)
            {
                float dx = pos.x - refPos.x;
                float dy = pos.y - refPos.y;
                float dz = pos.z - refPos.z;
                float sqrDist = dx * dx + dy * dy + dz * dz;
                if (sqrDist <= 900f) within30++;
                if (sqrDist <= 6400f) within80++;
            }
            if (CheckBotVisible(player, pos, hasCam, out _, out _, computeFrustumWhenHasSkin: false)) visible++;

            IAnimator bodyAnim = GetSafeBodyAnimator(player);
            if (bodyAnim != null && bodyAnim.enabled) animActive++;
        }

        scalars.BotsAlive = alive;
        scalars.BotsActive = active;
        scalars.BotsCombat = combat;
        scalars.BotsVisible = visible;
        scalars.BotsWithin30m = within30;
        scalars.BotsWithin80m = within80;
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
                EventBus.Emit("bot_load_start", "bots", new { loading, delayed, bots_alive = alive });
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
        if (_aiPaused) SetAiPaused(false);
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

    public void Set(string target, JsonNode value)
    {
        if (!CanHandle(target)) throw new ArgumentException($"Unsupported bot mutator '{target}'.");
        if (value == null) throw new ArgumentException($"Mutator '{target}' requires a non-null boolean value.");
        SetAiPaused((bool)CoreDomain.ConvertTokenToType(value, typeof(bool)));
    }

    public void Restore(string target, object savedState)
    {
        if (!CanHandle(target)) return;
        SetAiPaused(savedState is bool b && b);
    }

    // --- Actions ---

    private object ActionPauseAi(JsonObject body)
    {
        bool paused = body.GetBool("paused")
            ?? body.GetBool("enabled")
            ?? !_aiPaused;
        SetAiPaused(paused);
        return new { ai_paused = _aiPaused, paused_targets = _pausedTargets };
    }

    private object ActionClearBots(JsonObject body)
    {
        bool forceDesync = body.GetBool("force_desync") ?? false;
        if (!forceDesync && TryGetFikaConnectedPeerCount(out int humanPlayers, out bool isHeadless)
            && ((isHeadless && humanPlayers > 0) || (!isHeadless && humanPlayers > 1)))
        {
            throw new InvalidOperationException(
                $"Refusing bots/clear while {humanPlayers} FIKA human player(s) are in raid because direct BotDespawn bypasses HostGameController.DespawnBot and leaves ghost ObservedPlayers on peers. Pass '\"force_desync\": true' to override.");
        }

        BotsController botsController = GetBotsController();
        if (botsController == null || botsController.Bots == null)
        {
            return new { cleared = 0, failed = 0, active_remaining = 0, note = "No active BotsController" };
        }

        var snapshot = new List<BotOwner>();
        var seenPtrs = new HashSet<IntPtr>();
        var storage = botsController.Bots._internalStorage;
        if (storage != null)
        {
            foreach (var b in storage)
            {
                if (b != null && seenPtrs.Add(b.Pointer)) snapshot.Add(b);
            }
        }

        var queued = botsController.Bots._botsToAdd;
        var queuedPtrs = new HashSet<IntPtr>();
        if (queued != null && queued.Count > 0)
        {
            for (int i = 0; i < queued.Count; i++)
            {
                var b = queued[i];
                if (b != null)
                {
                    queuedPtrs.Add(b.Pointer);
                    if (seenPtrs.Add(b.Pointer)) snapshot.Add(b);
                }
            }
        }

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        IBotGame botGame = Singleton<IBotGame>.Instantiated ? Singleton<IBotGame>.Instance : null;
        var botGameUnityObj = botGame?.TryCast<UnityEngine.Object>();
        if (botGameUnityObj != null && !botGameUnityObj) botGame = null;

        int cleared = 0, queuedCleared = 0, failed = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            BotOwner bot = snapshot[i];
            if (bot == null) continue;
            try
            {
                Player player = bot.GetPlayer;
                bool wasAlreadyDead = bot.IsDead;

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

                if (wasAlreadyDead || (storage != null && storage.Contains(bot)))
                {
                    if (bot.BotsGroup != null) botsController.Bots.Remove(bot);
                    else storage?.Remove(bot);
                }

                if (queuedPtrs.Contains(bot.Pointer))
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

    private object ActionSpawnBots(JsonObject body)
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
        if (openZones == null || openZones.Count == 0)
        {
            throw new InvalidOperationException("BotSpawner has no open spawn zones available.");
        }

        int count = Math.Clamp(body.GetInt("count") ?? 5, 1, 30);
        string roleText = body.GetString("role") ?? "assault";
        string diffText = body.GetString("difficulty") ?? "normal";

        if (!Enum.TryParse<WildSpawnType>(roleText, ignoreCase: true, out var role))
            throw new ArgumentException($"Unknown WildSpawnType '{roleText}'.");
        if (!Enum.TryParse<BotDifficulty>(diffText, ignoreCase: true, out var difficulty))
            throw new ArgumentException($"Unknown BotDifficulty '{diffText}'.");

        var spawnParams = new BotSpawnParams();
        var task = spawner.SpawnBotByTypeForce(count, role, difficulty, spawnParams).AsManaged();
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
        var botSet = botsController?.Bots?._internalStorage;

        if (botsController == null || botSet == null || botSet.Count == 0)
        {
            var registered = gw != null ? gw.RegisteredPlayers : null;
            if (registered != null && registered.Count > 0)
            {
                Player localPlayer = gw != null ? gw.MainPlayer : null;
                IntPtr localPtr = localPlayer != null ? localPlayer.Pointer : IntPtr.Zero;
                bool hasRemotePlayer = false;
                for (int i = 0; i < registered.Count; i++)
                {
                    IPlayer ip = registered[i];
                    if (ip == null) continue;
                    var uo = ip.TryCast<UnityEngine.Object>();
                    if (uo != null && !uo) continue;
                    var ipBase = ip as Il2CppObjectBase;
                    if (localPtr != IntPtr.Zero && ipBase != null && ipBase.Pointer == localPtr) continue;
                    try { if (!ip.IsYourPlayer) { hasRemotePlayer = true; break; } } catch { }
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
                    bots = Array.Empty<object>()
                };
            }
        }

        BotSpawner spawner = botsController.BotSpawner;
        int creatorLoading = spawner?._botCreator?.BotsLoading ?? 0;
        int waitCount = spawner?.SpawnDelaysService?.WaitCount ?? 0;

        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam) GeometryUtility.CalculateFrustumPlanes(cam, EnsureFrustumPlanes());

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        bool hasMainPlayer = mainPlayer != null;
        bool hasRefPos = hasCam || hasMainPlayer;
        Vector3 refPos = hasCam ? cam.transform.position : (hasMainPlayer ? mainPlayer.Position : Vector3.zero);

        var rows = new List<object>();
        var anomalies = new List<string>();
        int aliveCount = 0, activeCount = 0, combatCount = 0, visibleCount = 0, stuckDeadCount = 0, staleVisionCount = 0;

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

                bool isActive = isAlive && bot.BotState == EBotState.Active &&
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
                bool inFrustum = false, rendererVisible = false;
                bool isVisible = hasPlayer && CheckBotVisible(player, pos, hasCam, out inFrustum, out rendererVisible);
                if (isAlive && isVisible) visibleCount++;

                var profile = hasPlayer ? player.Profile : null;
                var info = profile?.Info;
                var settings = info?.Settings;

                string brainName = null, activeLayer = null, lastDecision = null;
                try
                {
                    brainName = bot.Brain?.BaseBrain?.ShortName();
                    activeLayer = bot.Brain?.ActiveLayerName();
                    if (string.IsNullOrEmpty(activeLayer))
                        activeLayer = bot.Brain?.BaseBrain?.CurLayerInfo?.Name();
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
                    profile_id = bot.ProfileId ?? (hasPlayer ? player.ProfileId : null),
                    name = profile?.Nickname ?? bot.name,
                    role = settings?.Role.ToString(),
                    difficulty = settings?.BotDifficulty.ToString(),
                    side = info?.Side.ToString(),
                    alive = isAlive,
                    bot_is_dead = bot.IsDead,
                    health_is_alive = healthIsAlive,
                    stuck_dead = isStuckDead,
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
                    last_aggressor = lastAggressor
                });
            }
        }

        if (staleVisionCount >= 2)
        {
            anomalies.Add($"STALE_BOT_LOOK_SENSOR:stale={staleVisionCount}/{activeCount}");
        }

        int ragdollsActive = 0;
        var activeRagdolls = new List<object>();
        var deadWithoutCorpse = new List<object>();
        if (gw != null && gw._allPlayersEverExistedByProfileId != null)
        {
            foreach (var kv in gw._allPlayersEverExistedByProfileId)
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
                        double? weaponToPelvisM = null;
                        if (wrb != null)
                        {
                            weaponToPelvisM = Math.Round(Vector3.Distance(wrb.position, pelvisPos), 2);
                            float wav = wrb.angularVelocity.magnitude;
                            if (wav > maxAngVel) maxAngVel = wav;
                        }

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
                            weapon_to_pelvis_dist_m = weaponToPelvisM,
                            max_angular_vel = Math.Round(maxAngVel, 2)
                        });
                    }
                    catch { }
                }
                else if (corpse == null && p.HealthController != null && !p.HealthController.IsAlive)
                {
                    Vector3 pPos = p.Position;
                    deadWithoutCorpse.Add(new
                    {
                        game_object = p.name,
                        profile_id = p.ProfileId,
                        name = p.Profile?.Nickname,
                        role = p.Profile?.Info?.Settings?.Role.ToString(),
                        pos = new { x = Math.Round(pPos.x, 2), y = Math.Round(pPos.y, 2), z = Math.Round(pPos.z, 2) },
                        layer = p.gameObject.layer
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
                ai_paused = _aiPaused
            },
            counts = new
            {
                total_listed = rows.Count,
                alive = aliveCount,
                active = activeCount,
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

    private object BuildObservedPlayersSnapshot(GameWorld gw, Il2CppSystem.Collections.Generic.List<IPlayer> registered, bool hasEmptyBotsController)
    {
        Camera cam = CameraManager.Exist ? CameraManager.Instance?.Camera : null;
        bool hasCam = cam != null;
        if (hasCam) GeometryUtility.CalculateFrustumPlanes(cam, EnsureFrustumPlanes());

        Player mainPlayer = gw != null ? gw.MainPlayer : null;
        IntPtr mainPlayerPtr = mainPlayer != null ? mainPlayer.Pointer : IntPtr.Zero;
        bool hasRefPos = hasCam || mainPlayer != null;
        Vector3 refPos = hasCam ? cam.transform.position : (mainPlayer != null ? mainPlayer.Position : Vector3.zero);

        var rows = new List<object>();
        int aliveCount = 0, visibleCount = 0, aiCount = 0, humanPeerCount = 0;

        for (int i = 0; i < registered.Count; i++)
        {
            IPlayer ip = registered[i];
            if (ip == null) continue;
            var uo = ip.TryCast<UnityEngine.Object>();
            if (uo != null && !uo) continue;
            var ipBase = ip as Il2CppObjectBase;
            if (mainPlayerPtr != IntPtr.Zero && ipBase != null && ipBase.Pointer == mainPlayerPtr) continue;

            bool isYourPlayer;
            try { isYourPlayer = ip.IsYourPlayer; } catch { continue; }
            if (isYourPlayer) continue;

            bool isAlive = true;
            try { if (ip.HealthController != null) isAlive = ip.HealthController.IsAlive; } catch { }
            if (isAlive) aliveCount++;

            bool isAi = IsObservedAiOrBot(ip);
            if (isAi) aiCount++;
            else humanPeerCount++;

            Vector3 pos = Vector3.zero;
            try { pos = ip.Position; } catch { }
            float dist = hasRefPos ? Vector3.Distance(pos, refPos) : -1f;

            bool inFrustum = hasCam && GeometryUtility.TestPlanesAABB(
                EnsureFrustumPlanes(),
                new Bounds(pos + new Vector3(0f, 0.9f, 0f), new Vector3(0.8f, 1.8f, 0.8f)));
            bool visToCam = false;
            try { visToCam = ip.IsVisibleToCamera; } catch { }
            if (isAlive && (visToCam || inFrustum)) visibleCount++;

            string nick = null, role = null;
            try { nick = ip.TryCast<EFT.NextObservedPlayer.ObservedPlayerView>()?.NickName; } catch { }
            try
            {
                if (string.IsNullOrEmpty(nick)) nick = ip.Profile?.Nickname;
                role = ip.Profile?.Info?.Settings?.Role.ToString();
            }
            catch { }

            int ipId = -1;
            string ipProfileId = null, ipSide = null;
            try { ipId = ip.Id; } catch { }
            try { ipProfileId = ip.ProfileId; } catch { }
            try { ipSide = ip.Side.ToString(); } catch { }

            rows.Add(new
            {
                id = ipId,
                profile_id = ipProfileId,
                name = !string.IsNullOrEmpty(nick) ? nick : (RenderStackDomain.GetIl2CppRuntimeClassName(ipBase) ?? ip.GetType().Name),
                player_type = RenderStackDomain.GetIl2CppRuntimeClassName(ipBase) ?? ip.GetType().Name,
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
            source = "observed_players",
            has_empty_bots_controller = hasEmptyBotsController,
            spawner = new { ai_paused = _aiPaused },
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
            new()
            {
                Assembly = acAsm,
                Type = typeof(BotMemory).FullName,
                Method = nameof(BotMemory.ManualUpdate),
                Label = "BotMemory.ManualUpdate",
                ParameterTypes = new[] { typeof(float).AssemblyQualifiedName }
            },
            new() { Assembly = acAsm, Type = typeof(ShootData).FullName, Method = nameof(ShootData.ManualUpdate), Label = "ShootData.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotWeaponManager).FullName, Method = nameof(BotWeaponManager.ManualUpdate), Label = "BotWeaponManager.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotDoorOpener).FullName, Method = nameof(BotDoorOpener.ManualUpdate), Label = "BotDoorOpener.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotMedecine).FullName, Method = nameof(BotMedecine.ManualUpdate), Label = "BotMedecine.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotDogFight).FullName, Method = nameof(BotDogFight.ManualUpdate), Label = "BotDogFight.ManualUpdate" },
            new() { Assembly = acAsm, Type = typeof(BotStandBy).FullName, Method = nameof(BotStandBy.Update), Label = "BotStandBy.Update" }
        };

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
        string acAsm = typeof(PhysicsExtensions).Assembly.GetName().Name;
        string physExtType = typeof(PhysicsExtensions).FullName;
        string physAsm = typeof(Physics).Assembly.GetName().Name;
        string physType = typeof(Physics).FullName;
        string physSceneType = typeof(PhysicsScene).FullName;

        Type v3 = typeof(Vector3);
        Type ray = typeof(Ray);
        Type f32 = typeof(float);
        Type i32 = typeof(int);
        Type qti = typeof(QueryTriggerInteraction);
        Type hitRef = typeof(RaycastHit).MakeByRefType();
        Type hitArr = typeof(Il2CppStructArray<RaycastHit>);
        Type colArr = typeof(Il2CppReferenceArray<Collider>);

        ProbeTargetSpec PhysSpec(string typeFullName, string method, string label, params Type[] paramTypes) => new()
        {
            Assembly = physAsm,
            Type = typeFullName,
            Method = method,
            Label = label,
            ParameterTypes = paramTypes.Select(t => t.AssemblyQualifiedName).ToArray()
        };

        var targets = new List<ProbeTargetSpec>
        {
            // Unity 6 PhysicsScene entrypoints carry the overwhelming majority of direct IL2CPP callers
            // (Physics.Raycast(v3,dir,hit,dist[,mask]) wrappers are mostly AOT-inlined in EFT 1.3.5.1).
            PhysSpec(physSceneType, nameof(PhysicsScene.Raycast), "PhysicsScene.Raycast(v3,dir,hit,dist,mask,qti)", v3, v3, hitRef, f32, i32, qti),
            PhysSpec(physSceneType, nameof(PhysicsScene.Raycast), "PhysicsScene.Raycast(v3,dir,hits[],dist,mask,qti)", v3, v3, hitArr, f32, i32, qti),
            PhysSpec(physSceneType, nameof(PhysicsScene.Raycast), "PhysicsScene.Raycast(v3,dir,dist,mask,qti)", v3, v3, f32, i32, qti),
            PhysSpec(physSceneType, nameof(PhysicsScene.SphereCast), "PhysicsScene.SphereCast(v3,r,dir,hit,dist,mask,qti)", v3, f32, v3, hitRef, f32, i32, qti),
            PhysSpec(physType, nameof(Physics.Linecast), "Physics.Linecast(hit)", v3, v3, hitRef, i32, qti),
            PhysSpec(physType, nameof(Physics.Linecast), "Physics.Linecast(bool)", v3, v3, i32, qti),
            PhysSpec(physType, nameof(Physics.SphereCast), "Physics.SphereCast(ray,r,hit,dist,mask,qti)", ray, f32, hitRef, f32, i32, qti),
            PhysSpec(physType, nameof(Physics.OverlapSphereNonAlloc), "Physics.OverlapSphereNonAlloc", v3, f32, colArr, i32, qti),
            new() { Assembly = acAsm, Type = physExtType, Method = nameof(PhysicsExtensions.Raycast), Label = "PhysicsExtensions.Raycast" },
            new()
            {
                Assembly = acAsm,
                Type = physExtType,
                Method = nameof(PhysicsExtensions.Linecast),
                Label = "PhysicsExtensions.Linecast",
                ParameterTypes = new[]
                {
                    v3.AssemblyQualifiedName,
                    v3.AssemblyQualifiedName,
                    hitRef.AssemblyQualifiedName,
                    typeof(LayerMask).AssemblyQualifiedName,
                    typeof(bool).AssemblyQualifiedName,
                    hitArr.AssemblyQualifiedName,
                    typeof(Il2CppSystem.Func<RaycastHit, bool>).AssemblyQualifiedName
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

    // --- PauseAI via ModulePatch (SPT 5.0 IL2CPP, verified non-inlined & non-shared) ---

    private sealed class BotOwnerUpdateManualPausePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
            => typeof(BotOwner).GetMethod(nameof(BotOwner.UpdateManual), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        [PatchPrefix]
        private static bool Prefix() => !_aiPaused;
    }

    private sealed class BotOwnerFixedUpdatePausePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
            => typeof(BotOwner).GetMethod(nameof(BotOwner.FixedUpdate), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        [PatchPrefix]
        private static bool Prefix() => !_aiPaused;
    }

    private sealed class AiCoreControllerUpdatePausePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
            => typeof(AICoreController).GetMethod(nameof(AICoreController.Update), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        [PatchPrefix]
        private static bool Prefix() => !_aiPaused;
    }

    private static void SetAiPaused(bool paused)
    {
        if (paused == _aiPaused && (!paused || _updateManualPatch != null)) return;

        if (paused)
        {
            var patched = new List<string>(3);
            try
            {
                if (_updateManualPatch == null)
                {
                    _updateManualPatch = new BotOwnerUpdateManualPausePatch();
                    _updateManualPatch.Enable();
                }
                patched.Add("BotOwner.UpdateManual");

                if (_fixedUpdatePatch == null)
                {
                    _fixedUpdatePatch = new BotOwnerFixedUpdatePausePatch();
                    _fixedUpdatePatch.Enable();
                }
                patched.Add("BotOwner.FixedUpdate");

                if (_aiCorePatch == null)
                {
                    _aiCorePatch = new AiCoreControllerUpdatePausePatch();
                    _aiCorePatch.Enable();
                }
                patched.Add("AICoreController.Update");

                _pausedTargets = patched.ToArray();
                _aiPaused = true;
            }
            catch (Exception ex)
            {
                DisablePausePatches();
                Plugin.Log?.LogWarning($"[ODT-Telemetry] PauseAI ModulePatch failed: {ex.Message}");
                throw;
            }
        }
        else
        {
            _aiPaused = false;
            DisablePausePatches();
        }

        EventBus.Emit("bots_pause_ai", "bots", new { paused = _aiPaused, paused_targets = _pausedTargets });
    }

    private static void DisablePausePatches()
    {
        _pausedTargets = Array.Empty<string>();
        if (_updateManualPatch != null) { try { _updateManualPatch.Disable(); } catch { } _updateManualPatch = null; }
        if (_fixedUpdatePatch != null) { try { _fixedUpdatePatch.Disable(); } catch { } _fixedUpdatePatch = null; }
        if (_aiCorePatch != null) { try { _aiCorePatch.Disable(); } catch { } _aiCorePatch = null; }
    }

    // --- FIKA 5.0 Optional Reflection Bridge (zero compile-time dependency on Fika.Core) ---

    private static bool _fikaReflectChecked;
    private static Type _fikaPlayerType;
    private static MethodInfo _tryCastFikaPlayer;
    private static FieldInfo _fikaIsObservedAiField;
    private static PropertyInfo _fikaIsObservedAiProp;
    private static Type _fikaCoopHandlerType;
    private static MethodInfo _fikaTryGetCoopHandler;
    private static PropertyInfo _fikaHumanPlayersProp;

    private static void EnsureFikaReflectionResolved()
    {
        if (_fikaReflectChecked) return;
        try
        {
            var plugins = BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null || !plugins.TryGetValue("com.fika.core", out var info))
            {
                if (plugins != null && plugins.Count > 0) _fikaReflectChecked = true;
                return;
            }
            _fikaReflectChecked = true;
            Assembly fikaAsm = info?.Instance?.GetType().Assembly;
            if (fikaAsm == null) return;

            _fikaPlayerType = fikaAsm.GetType("Fika.Core.Main.Players.FikaPlayer");
            if (_fikaPlayerType != null)
            {
                _fikaIsObservedAiField = _fikaPlayerType.GetField("IsObservedAI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _fikaIsObservedAiProp = _fikaPlayerType.GetProperty("IsObservedAI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var openTryCast = typeof(Il2CppObjectBase).GetMethod(nameof(Il2CppObjectBase.TryCast), BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (openTryCast != null)
                    _tryCastFikaPlayer = openTryCast.MakeGenericMethod(_fikaPlayerType);
            }

            _fikaCoopHandlerType = fikaAsm.GetType("Fika.Core.Main.Components.CoopHandler");
            if (_fikaCoopHandlerType != null)
            {
                _fikaTryGetCoopHandler = _fikaCoopHandlerType.GetMethod("TryGetCoopHandler", BindingFlags.Public | BindingFlags.Static);
                _fikaHumanPlayersProp = _fikaCoopHandlerType.GetProperty("HumanPlayers", BindingFlags.Public | BindingFlags.Instance);
            }
        }
        catch { }
    }

    internal static bool TryGetFikaConnectedPeerCount(out int humanPlayers, out bool isHeadless)
    {
        humanPlayers = 0;
        isHeadless = Il2CppSymbolResolver.IsHeadlessRuntime();
        EnsureFikaReflectionResolved();
        if (_fikaTryGetCoopHandler == null || _fikaHumanPlayersProp == null) return false;
        try
        {
            object[] args = new object[1];
            if (_fikaTryGetCoopHandler.Invoke(null, args) is bool ok && ok && args[0] != null)
            {
                if (_fikaHumanPlayersProp.GetValue(args[0]) is System.Collections.ICollection col)
                {
                    humanPlayers = col.Count;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryReadFikaObservedAi(Il2CppObjectBase obj)
    {
        if (obj == null) return false;
        EnsureFikaReflectionResolved();
        if (_fikaPlayerType == null || (_fikaIsObservedAiField == null && _fikaIsObservedAiProp == null))
            return false;
        try
        {
            object fikaObj = _fikaPlayerType.IsInstanceOfType(obj)
                ? (object)obj
                : _tryCastFikaPlayer?.Invoke(obj, null);
            if (fikaObj == null) return false;
            if (_fikaIsObservedAiField != null)
                return _fikaIsObservedAiField.GetValue(fikaObj) is bool fb && fb;
            if (_fikaIsObservedAiProp != null)
                return _fikaIsObservedAiProp.GetValue(fikaObj) is bool pb && pb;
        }
        catch { }
        return false;
    }

    private static bool IsPlayerAiOrFikaObservedAi(Player p)
    {
        if (p == null) return false;
        try { if (p.IsAI) return true; } catch { }
        return TryReadFikaObservedAi(p);
    }

    private static bool IsObservedAiOrBot(IPlayer ip)
    {
        if (ip == null) return false;
        try { if (ip.IsAI) return true; } catch { }
        if (TryReadFikaObservedAi(ip as Il2CppObjectBase)) return true;
        // On non-FIKA clients without BotsController (e.g. EFT NextObservedPlayer in singleplayer), keep true fallback only when FIKA is absent.
        var plugins = BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance?.Plugins;
        bool hasFika = plugins != null && plugins.ContainsKey("com.fika.core");
        return !hasFika;
    }

    // --- Helpers ---

    private static BotsController GetBotsController()
    {
        if (!Singleton<IBotGame>.Instantiated) return null;
        IBotGame botGame = Singleton<IBotGame>.Instance;
        if (botGame == null) return null;
        var uo = botGame.TryCast<UnityEngine.Object>();
        if (uo != null && !uo) return null;
        return botGame.BotsController;
    }

    private bool CheckBotVisible(Player player, Vector3 pos, bool hasCam, out bool inFrustum, out bool rendererVisible, bool computeFrustumWhenHasSkin = true)
    {
        rendererVisible = false;
        bool hasAnySkin = false;
        PlayerBody body = player.PlayerBody;
        if (body != null && body.BodySkins != null)
        {
            foreach (var kv in body.BodySkins)
            {
                var skin = kv.Value;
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

        if (hasAnySkin && !computeFrustumWhenHasSkin)
        {
            inFrustum = rendererVisible;
            return rendererVisible;
        }

        inFrustum = hasCam && GeometryUtility.TestPlanesAABB(
            EnsureFrustumPlanes(),
            new Bounds(new Vector3 { x = pos.x, y = pos.y + 0.9f, z = pos.z }, new Vector3 { x = 0.8f, y = 1.8f, z = 0.8f }));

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
}
