using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.InputSystem;
using EFT.InventoryLogic;
using EFT.UI.Screens;
using OdtTelemetry.Core;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Domains;

internal sealed class RaidControlDomain : ITelemetryDomain
{
    private static volatile bool _freezeInput;
    private InputManagerUpdateBlockPatch _updateBlockPatch;
    private bool _inputBlockerInstalled;
    private bool _wasInRaid;

    public string Name => "raid";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterAction("raid", "pose", ActionPose);
        registry.RegisterAction("raid", "freeze_cam", ActionFreezeCam);
        registry.RegisterAction("raid", "ads", ActionAds);
        registry.RegisterAction("menu", "state", ActionMenuState);
        registry.RegisterAction("menu", "leave_raid", ActionLeaveRaid);
    }

    internal static bool IsHeadlessRuntime()
        => Il2CppSymbolResolver.IsHeadlessRuntime();

    internal static bool IsGameWorldInRaid(GameWorld gw)
        => Il2CppSymbolResolver.IsGameWorldInRaid(gw);

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inHideout = gw != null && gw.TryCast<HideoutGameWorld>() != null;
        Player player = gw != null ? gw.MainPlayer : null;
        bool inRaid = IsGameWorldInRaid(gw);

        scalars.InRaid = inRaid;
        scalars.InHideout = inHideout;

        if (_wasInRaid && !inRaid && _freezeInput)
        {
            _freezeInput = false;
            EventBus.Emit("freeze_cam_auto_cleared", "raid", new { reason = "exited_raid" });
            Plugin.Log?.LogInfo("[ODT-Telemetry] Automatically cleared freeze_cam on raid exit.");
        }
        _wasInRaid = inRaid;

        if (gw != null && !string.IsNullOrEmpty(gw.LocationId))
        {
            scalars.MapId = gw.LocationId;
        }
        else if (inHideout)
        {
            scalars.MapId = "hideout";
        }
        else
        {
            string sceneName = SceneManager.GetActiveScene().name;
            scalars.MapId = string.IsNullOrEmpty(sceneName) ? "menu" : sceneName;
        }

        if (player == null)
        {
            scalars.PosX = 0f;
            scalars.PosY = 0f;
            scalars.PosZ = 0f;
            scalars.Yaw = 0f;
            scalars.Pitch = 0f;
            scalars.IsScoped = false;
            scalars.OpticTpl = null;
            return;
        }

        Vector3 pos = player.Position;
        Vector2 rot = player.Rotation;
        scalars.PosX = pos.x;
        scalars.PosY = pos.y;
        scalars.PosZ = pos.z;
        scalars.Yaw = rot.x;
        scalars.Pitch = rot.y;

        DetectOpticState(player, out bool isScoped, out string opticTpl);
        scalars.IsScoped = isScoped;
        scalars.OpticTpl = opticTpl;
    }

    internal void ClearFreezeCam()
    {
        if (_freezeInput)
        {
            _freezeInput = false;
            EventBus.Emit("freeze_cam_auto_cleared", "raid", new { reason = "remote_control_disabled" });
        }
    }

    public void OnShutdown()
    {
        _freezeInput = false;
        _wasInRaid = false;
        if (_updateBlockPatch != null)
        {
            try { _updateBlockPatch.Disable(); }
            catch (Exception ex) { Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed disabling InputManager.Update freeze patch: {ex.Message}"); }
            _updateBlockPatch = null;
        }
        _inputBlockerInstalled = false;
    }

    // -------------------------------------------------------------------------
    // Safe Optic Detection (never indexes empty ScopeAimTransforms or touches _Scales)
    // -------------------------------------------------------------------------

    private static void DetectOpticState(Player player, out bool isScoped, out string opticTpl)
    {
        isScoped = false;
        opticTpl = null;

        ProceduralWeaponAnimation pwa = player.ProceduralWeaponAnimation;
        if (pwa == null || !pwa.IsAiming)
        {
            return;
        }

        var scopeTransforms = pwa.ScopeAimTransforms;
        if (scopeTransforms == null || scopeTransforms.Count == 0)
        {
            return;
        }

        ProceduralWeaponAnimation.SightNBone scope = pwa.CurrentScope;
        if (scope == null)
        {
            return;
        }

        var cache = scope.ScopePrefabCache;
        if (cache == null || cache.ModesCount <= 0 || !cache.CurrentModHasOptics)
        {
            return;
        }

        bool relatesToOptics = scope.BoneRelatesToOptics;
        if (!relatesToOptics)
        {
            // Check whether a sibling bone on the same ScopePrefabCache owns the optic bone
            // (integrated hybrid sights like Elcan / NcSTAR ADO / G36 HKV have a 1x backup bone).
            bool hasSiblingOpticBone = false;
            for (int i = 0; i < scopeTransforms.Count; i++)
            {
                var other = scopeTransforms[i];
                if (other != null &&
                    other.Pointer != scope.Pointer &&
                    other.ScopePrefabCache != null &&
                    other.ScopePrefabCache.Pointer == cache.Pointer &&
                    other.BoneRelatesToOptics)
                {
                    hasSiblingOpticBone = true;
                    break;
                }
            }
            if (hasSiblingOpticBone)
            {
                return;
            }
        }

        isScoped = true;

        // Read template ID from SightComponent/Item without touching LensRenderer or _Scales.
        SightComponent mod = scope.Mod;
        if (mod?.Item != null)
        {
            opticTpl = mod.Item.StringTemplateId;
        }
        if (string.IsNullOrEmpty(opticTpl) && cache.CurrentModOpticSight != null)
        {
            opticTpl = cache.CurrentModOpticSight.name;
        }
    }

    // -------------------------------------------------------------------------
    // Lazy Input Freeze ModulePatch (SPT 5.0 IL2CPP: Update + FixedUpdate)
    // -------------------------------------------------------------------------

    private sealed class InputManagerUpdateBlockPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(InputManager).GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        [PatchPrefix]
        private static bool Prefix() => !_freezeInput;
    }

    private Exception EnsureInputBlockerInstalled()
    {
        if (_inputBlockerInstalled) return null;

        try
        {
            _updateBlockPatch = new InputManagerUpdateBlockPatch();
            _updateBlockPatch.Enable();
            _inputBlockerInstalled = true;
            Plugin.Log?.LogDebug("[ODT-Telemetry] Input blocker installed via ModulePatch on InputManager.Update");
            return null;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed installing InputManager freeze patch: {ex.Message}");
            if (_updateBlockPatch != null)
            {
                try { _updateBlockPatch.Disable(); } catch { }
                _updateBlockPatch = null;
            }
            return ex;
        }
    }

    // -------------------------------------------------------------------------
    // Actions: raid/pose, raid/freeze_cam, raid/ads, menu/state, menu/leave_raid
    // -------------------------------------------------------------------------

    private sealed class SavedPose
    {
        [JsonPropertyName("map")] public string Map { get; set; }
        [JsonPropertyName("x")] public float X { get; set; }
        [JsonPropertyName("y")] public float Y { get; set; }
        [JsonPropertyName("z")] public float Z { get; set; }
        [JsonPropertyName("yaw")] public float Yaw { get; set; }
        [JsonPropertyName("pitch")] public float Pitch { get; set; }
        [JsonPropertyName("saved_at")] public string SavedAt { get; set; }
    }

    private static string PosesFilePath => Path.Combine(Plugin.PluginDir, "presets", "poses.json");

    private static Dictionary<string, SavedPose> LoadPoses()
    {
        string path = PosesFilePath;
        if (!File.Exists(path))
        {
            return new Dictionary<string, SavedPose>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = TelemetryJson.Deserialize<Dictionary<string, SavedPose>>(json);
            return parsed != null
                ? new Dictionary<string, SavedPose>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SavedPose>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed reading poses.json: {ex.Message}");
            return new Dictionary<string, SavedPose>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SavePoses(Dictionary<string, SavedPose> poses)
    {
        string path = PosesFilePath;
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(tmp, TelemetryJson.SerializeIndented(poses), new UTF8Encoding(false));
            RingRecorder.ReplaceFileAtomic(tmp, path);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private object ActionPose(JsonObject body)
    {
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        Player player = gw != null ? gw.MainPlayer : null;
        string currentMap = (gw != null && !string.IsNullOrEmpty(gw.LocationId))
            ? gw.LocationId
            : (gw != null && gw.TryCast<HideoutGameWorld>() != null ? "hideout" : SceneManager.GetActiveScene().name);

        string actionAlias = body.GetString("action")?.Trim();
        string nameAlias = body.GetString("name");
        string saveName = body.GetString("save");
        string loadName = body.GetString("load");
        if (string.IsNullOrWhiteSpace(saveName) && string.Equals(actionAlias, "save", StringComparison.OrdinalIgnoreCase))
        {
            saveName = nameAlias;
            if (string.IsNullOrWhiteSpace(saveName))
            {
                throw new ArgumentException("raid/pose with action='save' requires 'name'.");
            }
        }
        if (string.IsNullOrWhiteSpace(loadName) && string.Equals(actionAlias, "load", StringComparison.OrdinalIgnoreCase))
        {
            loadName = nameAlias;
            if (string.IsNullOrWhiteSpace(loadName))
            {
                throw new ArgumentException("raid/pose with action='load' requires 'name'.");
            }
        }

        float? x = body.GetFloat("x");
        float? y = body.GetFloat("y");
        float? z = body.GetFloat("z");
        float? yaw = body.GetFloat("yaw");
        float? pitch = body.GetFloat("pitch");

        if (x.HasValue) ValidateFiniteFloat(x.Value, "x");
        if (y.HasValue) ValidateFiniteFloat(y.Value, "y");
        if (z.HasValue) ValidateFiniteFloat(z.Value, "z");
        if (yaw.HasValue) ValidateFiniteFloat(yaw.Value, "yaw");
        if (pitch.HasValue) ValidateFiniteFloat(pitch.Value, "pitch");

        if (!string.IsNullOrWhiteSpace(saveName))
        {
            if (player == null) throw new InvalidOperationException("Cannot save pose: MainPlayer is not active.");
            Vector3 pos = player.Position;
            Vector2 rot = player.Rotation;
            ValidateFiniteFloat(pos.x, "x");
            ValidateFiniteFloat(pos.y, "y");
            ValidateFiniteFloat(pos.z, "z");
            ValidateFiniteFloat(rot.x, "yaw");
            ValidateFiniteFloat(rot.y, "pitch");
            var pose = new SavedPose
            {
                Map = currentMap,
                X = pos.x,
                Y = pos.y,
                Z = pos.z,
                Yaw = rot.x,
                Pitch = rot.y,
                SavedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss")
            };

            var poses = LoadPoses();
            poses[saveName.Trim()] = pose;
            SavePoses(poses);

            EventBus.Emit("pose_saved", "raid", new { name = saveName.Trim(), map = currentMap, x = pos.x, y = pos.y, z = pos.z });
            return new
            {
                action = "saved",
                name = saveName.Trim(),
                pose,
                total_saved = poses.Count
            };
        }

        if (!string.IsNullOrWhiteSpace(loadName))
        {
            if (player == null) throw new InvalidOperationException("Cannot load pose: MainPlayer is not active.");
            var poses = LoadPoses();
            if (!poses.TryGetValue(loadName.Trim(), out var pose))
            {
                throw new KeyNotFoundException($"Saved pose '{loadName}' not found in {PosesFilePath}.");
            }

            ValidateFiniteFloat(pose.X, "pose.x");
            ValidateFiniteFloat(pose.Y, "pose.y");
            ValidateFiniteFloat(pose.Z, "pose.z");
            ValidateFiniteFloat(pose.Yaw, "pose.yaw");
            ValidateFiniteFloat(pose.Pitch, "pose.pitch");

            bool mapMismatch = !string.IsNullOrEmpty(pose.Map) &&
                !string.Equals(pose.Map, currentMap, StringComparison.OrdinalIgnoreCase);
            bool force = body.GetBool("force") ?? false;
            if (mapMismatch && !force)
            {
                throw new InvalidOperationException(
                    $"Saved pose '{loadName.Trim()}' belongs to map '{pose.Map}', but current map is '{currentMap}'. Pass '\"force\": true' to teleport anyway.");
            }

            player.Teleport(new Vector3(pose.X, pose.Y, pose.Z), onServerToo: false);
            if (player.MovementContext != null)
            {
                player.MovementContext.Rotation = new Vector2(pose.Yaw, pose.Pitch);
            }

            Vector2 achievedRot = player.Rotation;
            float achievedYaw = achievedRot.x;
            float achievedPitch = achievedRot.y;

            EventBus.Emit("pose_loaded", "raid", new
            {
                name = loadName.Trim(),
                map = currentMap,
                pose.X,
                pose.Y,
                pose.Z,
                achieved_yaw = achievedYaw,
                achieved_pitch = achievedPitch,
                map_mismatch = mapMismatch
            });
            return new
            {
                action = "loaded",
                name = loadName.Trim(),
                pose,
                current_map = currentMap,
                map_mismatch = mapMismatch,
                achieved_yaw = achievedYaw,
                achieved_pitch = achievedPitch
            };
        }

        bool hasAnyPos = x.HasValue || y.HasValue || z.HasValue;
        bool hasAllPos = x.HasValue && y.HasValue && z.HasValue;
        if (hasAnyPos && !hasAllPos)
        {
            throw new ArgumentException("x, y, and z must all be provided together");
        }

        bool hasRot = yaw.HasValue || pitch.HasValue;
        if (hasAllPos || hasRot)
        {
            if (player == null) throw new InvalidOperationException("Cannot update pose: MainPlayer is not active.");
            if (hasAllPos)
            {
                player.Teleport(new Vector3(x.Value, y.Value, z.Value), onServerToo: false);
            }

            if (hasRot && player.MovementContext != null)
            {
                Vector2 curRot = player.Rotation;
                float targetYaw = yaw ?? curRot.x;
                float targetPitch = pitch ?? curRot.y;
                player.MovementContext.Rotation = new Vector2(targetYaw, targetPitch);
            }

            Vector3 actualPos = player.Position;
            Vector2 achievedRot = player.Rotation;
            float achievedYaw = achievedRot.x;
            float achievedPitch = achievedRot.y;

            string poseAction = hasAllPos ? "teleported" : "rotated";
            EventBus.Emit(hasAllPos ? "pose_teleported" : "pose_rotated", "raid", new
            {
                map = currentMap,
                x = actualPos.x,
                y = actualPos.y,
                z = actualPos.z,
                yaw = achievedYaw,
                pitch = achievedPitch
            });
            return new
            {
                action = poseAction,
                map = currentMap,
                x = actualPos.x,
                y = actualPos.y,
                z = actualPos.z,
                yaw = achievedYaw,
                pitch = achievedPitch,
                achieved_yaw = achievedYaw,
                achieved_pitch = achievedPitch
            };
        }

        // Empty body: return current pose + all saved poses
        var savedPoses = LoadPoses();
        object currentPose = player != null ? new
        {
            map = currentMap,
            x = Math.Round(player.Position.x, 3),
            y = Math.Round(player.Position.y, 3),
            z = Math.Round(player.Position.z, 3),
            yaw = Math.Round(player.Rotation.x, 2),
            pitch = Math.Round(player.Rotation.y, 2)
        } : null;

        return new
        {
            current = currentPose,
            poses_file = PosesFilePath,
            saved_poses = savedPoses
        };
    }

    private static void ValidateFiniteFloat(float value, string name)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw new ArgumentException($"Pose parameter '{name}' must be a finite number (got {value}).");
        }
    }

    private object ActionFreezeCam(JsonObject body)
    {
        bool wasEnabled = _freezeInput;
        bool enabled = body.GetBool("enabled") ?? !_freezeInput;
        if (enabled)
        {
            Exception patchError = EnsureInputBlockerInstalled();
            if (!_inputBlockerInstalled)
            {
                _freezeInput = false;
                throw new InvalidOperationException(
                    $"Cannot enable freeze_cam: InputManager freeze patch failed ({patchError?.Message ?? "unknown error"}).");
            }
        }
        _freezeInput = enabled;

        EventBus.Emit("freeze_cam", "raid", new { enabled = _freezeInput, was_enabled = wasEnabled, patched = _inputBlockerInstalled });
        return new
        {
            enabled = _freezeInput,
            was_enabled = wasEnabled,
            patched = _inputBlockerInstalled
        };
    }

    private object ActionAds(JsonObject body)
    {
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        Player player = gw != null ? gw.MainPlayer : null;
        if (player == null)
        {
            throw new InvalidOperationException("Cannot toggle ADS: MainPlayer is not active.");
        }

        bool aiming = body.GetBool("aiming")
            ?? body.GetBool("aim")
            ?? body.GetBool("enabled")
            ?? true;
        int? aimIndex = body.GetInt("aim_index");
        var pwa = player.ProceduralWeaponAnimation;

        var fc = player.HandsController?.TryCast<Player.FirearmController>();
        var ifc = fc == null ? player.HandsController?.TryCast<IFirearmHandsController>() : null;
        if (fc != null)
        {
            if (aimIndex.HasValue)
            {
                int idx = aimIndex.Value;
                int availableCount = pwa?.ScopeAimTransforms?.Count ?? 0;
                if (idx < 0 || pwa == null || pwa.ScopeAimTransforms == null || idx >= availableCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(aimIndex),
                        idx,
                        $"aim_index {idx} is out of range (available ScopeAimTransforms count: {availableCount}).");
                }
                fc.ChangeAimingMode(idx);
            }
            fc.SetAim(aiming);
        }
        else if (ifc != null)
        {
            if (aimIndex.HasValue)
            {
                throw new InvalidOperationException(
                    $"Cannot apply aim_index ({aimIndex.Value}): HandsController ({player.HandsController.GetType().Name}) does not support ChangeAimingMode (requires Player.FirearmController).");
            }
            ifc.SetAim(aiming);
        }
        else
        {
            throw new InvalidOperationException($"MainPlayer HandsController ({player.HandsController?.GetType().Name ?? "null"}) is not a firearm controller.");
        }

        EventBus.Emit("ads_set", "raid", new { aiming, aim_index = aimIndex });
        return new
        {
            aiming,
            aim_index = aimIndex,
            is_aiming = pwa != null && pwa.IsAiming,
            current_aim_index = pwa != null ? pwa.AimIndex : -1
        };
    }

    private object ActionMenuState(JsonObject body)
    {
        var screenCtrl = EftScreenManager.Instance?.CurrentScreenController;
        string screenType = screenCtrl != null ? screenCtrl.ScreenType.ToString() : "None";
        string screenController = screenCtrl?.GetType().Name;

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inHideout = gw != null && gw.TryCast<HideoutGameWorld>() != null;
        Player player = gw != null ? gw.MainPlayer : null;
        bool inRaid = IsGameWorldInRaid(gw);

        string map = (gw != null && !string.IsNullOrEmpty(gw.LocationId))
            ? gw.LocationId
            : (inHideout ? "hideout" : SceneManager.GetActiveScene().name);

        string profileId = null;
        string profileName = null;
        if (player != null && player.Profile != null)
        {
            profileId = player.Profile.Id;
            profileName = player.Profile.Nickname;
        }
        else if (TarkovApplication.Exist(out var app) && app != null && app.Session?.Profile != null)
        {
            profileId = app.Session.Profile.Id;
            profileName = app.Session.Profile.Nickname;
        }

        AbstractGame game = Singleton<AbstractGame>.Instantiated ? Singleton<AbstractGame>.Instance : null;
        float raidElapsedSec = 0f;
        if (game != null)
        {
            try
            {
                raidElapsedSec = game.GameTimer != null ? game.GameTimer.PastTimeSeconds() : game.PastTime;
            }
            catch
            {
                raidElapsedSec = 0f;
            }
        }

        return new
        {
            screen_type = screenType,
            screen_controller = screenController,
            in_raid = inRaid,
            in_hideout = inHideout,
            map,
            profile_id = profileId,
            profile_name = profileName,
            raid_elapsed_s = Math.Round(raidElapsedSec, 2),
            game_status = game != null ? game.Status.ToString() : null,
            game_type = game?.GetType().Name
        };
    }

    internal static bool IsHeadlessRaidStarted()
    {
        if (!Il2CppSymbolResolver.IsHeadlessRuntime()) return false;
        try
        {
            if (Singleton<AbstractGame>.Instantiated)
            {
                var ag = Singleton<AbstractGame>.Instance;
                if (ag != null && ag.Status == GameStatus.Started && ag.TryCast<HideoutGame>() == null)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    internal static bool IsAbstractGameInRaid(AbstractGame game, GameWorld gw, bool isHeadless)
    {
        if (game == null) return false;
        if (game.InRaid) return true;
        if (!isHeadless) return false;
        if (game.TryCast<HideoutGame>() != null) return false;
        GameStatus status = game.Status;
        return status == GameStatus.Started
            || status == GameStatus.Starting
            || status == GameStatus.Running
            || status == GameStatus.Runned
            || IsGameWorldInRaid(gw);
    }

    private object ActionLeaveRaid(JsonObject body)
    {
        bool isHeadless = IsHeadlessRuntime();
        AbstractGame game = Singleton<AbstractGame>.Instantiated ? Singleton<AbstractGame>.Instance : null;
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (!IsAbstractGameInRaid(game, gw, isHeadless))
        {
            throw new InvalidOperationException("No active local raid to leave.");
        }

        if (game.Status == GameStatus.Stopping || game.Status == GameStatus.Stopped)
        {
            throw new InvalidOperationException($"Cannot leave raid: raid is already {game.Status}.");
        }

        bool forceDisconnectPeers = body.GetBool("force_disconnect_peers") ?? false;
        if (!forceDisconnectPeers && BotsDomain.TryGetFikaConnectedPeerCount(out int fikaHumans, out bool fikaHeadless)
            && ((fikaHeadless && fikaHumans > 0) || (!fikaHeadless && fikaHumans > 1)))
        {
            throw new InvalidOperationException(
                $"Refusing menu/leave_raid while {fikaHumans} FIKA human player(s) are connected to this raid (stopping the host disconnects peers). Pass '\"force_disconnect_peers\": true' to override.");
        }

        string profileId = game.ProfileId;
        if (string.IsNullOrEmpty(profileId) && gw != null)
        {
            var player = gw.MainPlayer;
            if (player != null && player.Profile != null)
            {
                profileId = player.ProfileId;
            }
        }
        if (string.IsNullOrEmpty(profileId))
        {
            if (isHeadless)
            {
                profileId = string.Empty; // Fika HeadlessGame.Stop accepts empty/null profileId
            }
            else
            {
                throw new InvalidOperationException("Could not resolve active ProfileId to stop raid.");
            }
        }

        string statusStr = body.GetString("exit_status");
        ExitStatus exitStatus = ExitStatus.Survived;
        if (!string.IsNullOrWhiteSpace(statusStr) &&
            !Enum.TryParse<ExitStatus>(statusStr.Trim(), ignoreCase: true, out exitStatus))
        {
            throw new ArgumentException($"Invalid exit_status '{statusStr}'. Expected: {string.Join(", ", Enum.GetNames(typeof(ExitStatus)))}.");
        }

        bool isGearLossStatus = exitStatus == ExitStatus.Left ||
            exitStatus == ExitStatus.Killed ||
            exitStatus == ExitStatus.MissingInAction;
        bool confirmGearLoss = body.GetBool("confirm_gear_loss") ?? false;
        if (isGearLossStatus && !confirmGearLoss)
        {
            throw new InvalidOperationException(
                $"Refusing exit_status '{exitStatus}' without confirm_gear_loss=true because it causes gear loss. Use 'Survived' (default) or pass '\"confirm_gear_loss\": true'.");
        }

        float delay = Math.Max(0f, body.GetFloat("delay") ?? 0f);

        var localGame = game.TryCast<BaseLocalGame<EftGamePlayerOwner>>();
        if (localGame != null)
        {
            localGame.Stop(profileId, exitStatus, null, delay);
        }
        else
        {
            MethodInfo stopMethod = game.GetType().GetMethod(
                "Stop",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(string), typeof(ExitStatus), typeof(string), typeof(float) },
                null);
            if (stopMethod == null)
            {
                throw new InvalidOperationException($"Active game '{game.GetType().FullName}' does not expose Stop(string, ExitStatus, string, float).");
            }
            stopMethod.Invoke(game, new object[] { profileId, exitStatus, null, delay });
        }

        EventBus.Emit("leave_raid", "raid", new { profile_id = profileId, exit_status = exitStatus.ToString(), delay }, mirrorEtw: true);
        return new
        {
            leaving = true,
            lands_on_session_result = true,
            profile_id = profileId,
            exit_status = exitStatus.ToString(),
            delay,
            game_type = game.GetType().Name
        };
    }
}
