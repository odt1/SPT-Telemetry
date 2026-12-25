using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Bots;
using EFT.UI;
using EFT.UI.Screens;
using JsonType;
using OdtTelemetry.Core;
using SPTushonka.Reflection.Il2Cpp;

namespace OdtTelemetry.Domains;

internal sealed class MenuAutomationDomain : ITelemetryDomain
{
    private static readonly Dictionary<string, string> LocationAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["reserve"] = "rezervbase",
        ["labs"] = "laboratory",
        ["lab"] = "laboratory",
        ["ground zero"] = "sandbox",
        ["groundzero"] = "sandbox",
        ["gz"] = "sandbox",
        ["factory"] = "factory4_day",
        ["streets"] = "tarkovstreets",
        ["customs"] = "bigmap",
        ["woods"] = "woods",
        ["shoreline"] = "shoreline",
        ["interchange"] = "interchange",
        ["lighthouse"] = "lighthouse"
    };

    public string Name => "menu";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterAction("menu", "start_raid", ActionStartRaid, "location", "bot_amount", "difficulty", "side", "time", "bosses", "allow_locked", "fika_host");
        registry.RegisterAction("menu", "select_character", ActionSelectCharacter, "mode");
    }

    private object ActionSelectCharacter(JsonObject body)
    {
        var screenCtrl = EftScreenManager.Instance?.CurrentScreenController;
        var charCtrl = screenCtrl?.TryCast<CharacterSelectionScreen.CharacterSelectionScreenController>();
        if (charCtrl == null)
        {
            string cur = screenCtrl != null ? screenCtrl.ScreenType.ToString() : "None";
            throw new InvalidOperationException($"Not on CharacterSelection screen (current screen: {cur}).");
        }
        if (charCtrl.Data == null || charCtrl.Data.Count == 0)
        {
            throw new InvalidOperationException("CharacterSelectionScreenController.Data has no slots.");
        }

        string modeArg = body.GetString("mode")?.Trim();
        EGameMode? requestedMode = null;
        if (!string.IsNullOrWhiteSpace(modeArg))
        {
            if (!Enum.TryParse<EGameMode>(modeArg, ignoreCase: true, out var parsed))
            {
                throw new ArgumentException($"Unknown EGameMode '{modeArg}'.");
            }
            requestedMode = parsed;
        }

        bool found = false;
        EGameMode chosenMode = default;
        CharacterSelectionProfileData chosenProfile = null;
        var slots = new List<object>();

        foreach (var kv in charCtrl.Data)
        {
            var p = kv.Value;
            bool selectable = p != null && p.HasProfile && p.IsSelectable;
            slots.Add(new
            {
                mode = kv.Key.ToString(),
                has_profile = p != null && p.HasProfile,
                is_selectable = p != null && p.IsSelectable,
                nickname = p?.Nickname,
                profile_id = p?.ProfileId,
                level = p?.Level
            });

            if (requestedMode.HasValue)
            {
                if (kv.Key == requestedMode.Value && selectable)
                {
                    chosenMode = kv.Key;
                    chosenProfile = p;
                    found = true;
                }
            }
            else if (!found && selectable)
            {
                chosenMode = kv.Key;
                chosenProfile = p;
                found = true;
            }
        }

        if (!found || chosenProfile == null)
        {
            throw new InvalidOperationException($"No selectable character profile slot found (requested mode={modeArg ?? "auto"}).");
        }

        charCtrl.Submit(chosenMode, chosenProfile);
        EventBus.Emit("select_character", "menu", new
        {
            mode = chosenMode.ToString(),
            nickname = chosenProfile.Nickname,
            profile_id = chosenProfile.ProfileId
        }, mirrorEtw: true);

        return new
        {
            submitted = true,
            mode = chosenMode.ToString(),
            nickname = chosenProfile.Nickname,
            profile_id = chosenProfile.ProfileId,
            level = chosenProfile.Level,
            slots
        };
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Menu domain has no 2Hz scalar updates.
    }

    public void OnShutdown()
    {
    }

    private object ActionStartRaid(JsonObject body)
    {
        if (Il2CppSymbolResolver.IsHeadlessRuntime())
        {
            throw new InvalidOperationException(
                "menu/start_raid is not supported under Fika.Headless (headless raids are initiated by FIKA clients/headless controller rather than TarkovApplication.OnReadyToStartMatchingAsync).");
        }

        var loadedPlugins = BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance?.Plugins;
        bool hasFikaCore = loadedPlugins != null && loadedPlugins.ContainsKey("com.fika.core");
        bool fikaHost = body.GetBool("fika_host") ?? false;
        if (hasFikaCore && !fikaHost)
        {
            throw new InvalidOperationException(
                "Fika.Core intercepts LocalGameMatching/LocalGameCreate and will hang if a raid is started without creating a FIKA match. Pass '\"fika_host\": true' to host a FIKA raid via FikaBackendUtils.CreateMatch, or launch from the FIKA UI.");
        }

        if (Singleton<GameWorld>.Instantiated)
        {
            var gw = Singleton<GameWorld>.Instance;
            if (RaidControlDomain.IsGameWorldInRaid(gw))
            {
                throw new InvalidOperationException("Already in an active raid. Call menu/leave_raid first.");
            }
        }

        if (Singleton<AbstractGame>.Instantiated)
        {
            var ag = Singleton<AbstractGame>.Instance;
            if (ag != null && ag.TryCast<HideoutGame>() == null)
            {
                throw new InvalidOperationException("Cannot start raid: an AbstractGame instance is already active.");
            }
        }

        var currentScreen = EftScreenManager.Instance?.CurrentScreenController?.ScreenType;
        if (currentScreen != EEftScreenType.MainMenu)
        {
            throw new InvalidOperationException($"Cannot start raid from screen '{currentScreen?.ToString() ?? "None"}'; client must be on MainMenu.");
        }

        if (!MonoBehaviourSingleton<MenuUI>.Instantiated)
        {
            throw new InvalidOperationException("Cannot start raid: MenuUI is not instantiated.");
        }

        if (!TarkovApplication.Exist(out var app) || app == null)
        {
            throw new InvalidOperationException("TarkovApplication instance is not available.");
        }

        var session = app.Session;
        if (session?.LocationSettings?.locations == null)
        {
            throw new InvalidOperationException("TarkovApplication.Session.LocationSettings is not initialized yet.");
        }

        if (app._raidSettings == null)
        {
            throw new InvalidOperationException("TarkovApplication._raidSettings is null.");
        }

        if (app._menuOperation == null)
        {
            throw new InvalidOperationException("TarkovApplication._menuOperation is null (client must be in the main menu).");
        }

        if (app._menuOperation.Failed)
        {
            throw new InvalidOperationException($"MainMenuShowOperation is in failed state: {app._menuOperation.Error}");
        }

        if (app._menuOperation.HealthController == null)
        {
            throw new InvalidOperationException("Cannot start raid: MainMenuShowOperation.HealthController is null (StoreProfile would throw NullReferenceException).");
        }

        var matchmaker = app.Matchmaker;
        if (matchmaker != null && matchmaker.IsSearchingForGame)
        {
            throw new InvalidOperationException("Cannot start raid: matchmaker is already searching for a game.");
        }

        string locationQuery = body.GetString("location");
        if (string.IsNullOrWhiteSpace(locationQuery))
        {
            throw new ArgumentException("menu/start_raid requires 'location' (e.g. 'tarkovstreets', 'bigmap', 'factory4_day', 'woods', 'shoreline', 'interchange', 'rezervbase', 'lighthouse', 'laboratory', 'sandbox').");
        }

        bool allowLocked = body.GetBool("allow_locked") ?? false;
        var location = ResolveLocation(session.LocationSettings, locationQuery, allowLocked, out var blockedMatch);
        if (location == null)
        {
            if (blockedMatch != null)
            {
                throw new InvalidOperationException(
                    $"Location '{blockedMatch.Id}' is disabled or locked (enabled={blockedMatch.Enabled}, locked={blockedMatch.Locked}). Pass '\"allow_locked\": true' to override.");
            }
            var availList = new List<string>();
            foreach (var kv in session.LocationSettings.locations)
            {
                var l = kv.Value;
                if (l != null && !l.IsHideout && l.Enabled && !l.Locked && !string.IsNullOrEmpty(l.Id))
                    availList.Add(l.Id);
            }
            var available = availList
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            throw new ArgumentException($"Unknown location '{locationQuery}'. Available: {string.Join(", ", available)}");
        }

        EBotAmount botAmount = ParseBotAmount(body.GetString("bot_amount"), EBotAmount.AsOnline);
        EBotDifficulty difficulty = ParseBotDifficulty(body.GetString("difficulty"), EBotDifficulty.AsOnline);
        ESideType side = ParseSide(body.GetString("side"), ESideType.Pmc);
        EDateTime selectedTime = ParseDateTime(body.GetString("time"), EDateTime.CURR);
        bool bosses = body.GetBool("bosses") ?? (botAmount != EBotAmount.NoBots);
        bool? randomWeather = body.GetBool("random_weather");
        bool? randomTime = body.GetBool("random_time");
        int? hourOfDay = body.GetInt("hour_of_day");
        if (hourOfDay.HasValue && (hourOfDay.Value < -1 || hourOfDay.Value > 23))
        {
            throw new ArgumentOutOfRangeException("hour_of_day", hourOfDay.Value, "hour_of_day must be in range -1..23 (-1 uses default).");
        }

        var rs = app._raidSettings;
        rs.SelectedLocation = location;
        rs.RaidMode = ERaidMode.Local;
        rs.Side = side;
        rs.SelectedDateTime = selectedTime;
        rs.BotSettings = new BotControllerSettings(isScavWars: false, botAmount);
        rs.WavesSettings = new WavesSettings(botAmount, difficulty, isBosses: bosses, isTaggedAndCursed: false);

        TimeAndWeatherSettings taw = rs.TimeAndWeatherSettings;
        if (randomWeather.HasValue) taw.IsRandomWeather = randomWeather.Value;
        if (randomTime.HasValue) taw.IsRandomTime = randomTime.Value;
        if (hourOfDay.HasValue) taw.HourOfDay = hourOfDay.Value;
        rs.TimeAndWeatherSettings = taw;

        // Do NOT set app._menuOperation.IsInSession = true here: IsInSession's setter nulls _healthController,
        // which causes MainMenuShowOperation.StoreProfile() inside OnReadyToStartMatchingAsync() to throw NRE.
        // TarkovApplication sets IsInSession = true internally after StoreProfile().

        EventBus.Emit("menu_start_raid", "menu", new
        {
            location = location.Id,
            side = side.ToString(),
            bot_amount = botAmount.ToString(),
            difficulty = difficulty.ToString(),
            time = selectedTime.ToString(),
            bosses
        }, mirrorEtw: true);

        // Fire-and-forget matching/loading; caller polls GET /status until in_raid == true.
        if (hasFikaCore && fikaHost)
        {
            StartFikaHostMatchAndRaid(loadedPlugins["com.fika.core"]?.Instance?.GetType().Assembly, app, rs);
        }
        else
        {
            Task matchingTask = app.OnReadyToStartMatchingAsync().AsManaged();
            matchingTask.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Plugin.Log?.LogError($"[ODT-Telemetry] menu/start_raid OnReadyToStartMatchingAsync faulted: {t.Exception}");
                }
            }, TaskScheduler.Default);
        }

        var notes = new List<string>
        {
            "In SPT 5.0 PVE_OFFLINE mode, post-spawn weather/set controls exact hour and weather (pre-raid TimeAndWeatherSettings may be overridden by LocalGame/server).",
            "In SPT 5.0 PVE_OFFLINE mode, non-NoBots bot_amount and bosses=false may be overridden by LocalGame/server settings."
        };

        return new
        {
            started = true,
            fika_host = hasFikaCore && fikaHost,
            location = location.Id,
            location_name = location.Name,
            raid_mode = rs.RaidMode.ToString(),
            side = rs.Side.ToString(),
            time = rs.SelectedDateTime.ToString(),
            bot_amount = botAmount.ToString(),
            difficulty = difficulty.ToString(),
            bosses,
            random_weather = taw.IsRandomWeather,
            random_time = taw.IsRandomTime,
            notes
        };
    }

    private static void StartFikaHostMatchAndRaid(System.Reflection.Assembly fikaAsm, TarkovApplication app, RaidSettings rs)
    {
        Type utilsType = fikaAsm?.GetType("Fika.Core.Main.Utils.FikaBackendUtils")
            ?? throw new InvalidOperationException("Fika.Core is loaded but FikaBackendUtils was not found.");
        var createMatch = utilsType.GetMethod(
            "CreateMatch",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(string), typeof(RaidSettings) },
            null)
            ?? throw new InvalidOperationException("FikaBackendUtils.CreateMatch(string, string, RaidSettings) was not found.");

        string profileId = null;
        string pmcName = null;
        try
        {
            var profProp = utilsType.GetProperty("Profile", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            object prof = profProp?.GetValue(null);
            profileId = prof?.GetType().GetProperty("ProfileId")?.GetValue(prof) as string;
            var nameProp = utilsType.GetProperty("PMCName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            pmcName = nameProp?.GetValue(null) as string;
        }
        catch { }

        if (string.IsNullOrWhiteSpace(profileId))
            profileId = app.Session?.Profile?.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(pmcName))
            pmcName = app.Session?.Profile?.Nickname ?? "Host";

        var createTask = createMatch.Invoke(null, new object[] { profileId, pmcName, rs }) as Task
            ?? throw new InvalidOperationException("FikaBackendUtils.CreateMatch did not return a Task.");

        _ = StartAfterFikaMatchAsync(createTask, app);
    }

    private static async Task StartAfterFikaMatchAsync(Task createTask, TarkovApplication app)
    {
        try
        {
            await createTask;
            await app.OnReadyToStartMatchingAsync().AsManaged();
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] menu/start_raid (fika_host) faulted: {ex}");
        }
    }

    private static LocationSettings.Location ResolveLocation(
        LocationSettings settings,
        string query,
        bool allowLocked,
        out LocationSettings.Location blockedMatch)
    {
        blockedMatch = null;
        var locs = settings.locations;
        string trimmed = query.Trim();
        string lookup = LocationAliases.TryGetValue(trimmed, out string canonical) ? canonical : trimmed;

        // 1. Exact Id match (case-insensitive; prefer enabled/unlocked if multiple match)
        LocationSettings.Location exactIdBlocked = null;
        foreach (var kv in locs)
        {
            var loc = kv.Value;
            if (loc != null && !loc.IsHideout && string.Equals(loc.Id, lookup, StringComparison.OrdinalIgnoreCase))
            {
                if (loc.Enabled && !loc.Locked) return loc;
                exactIdBlocked ??= loc;
            }
        }
        if (exactIdBlocked != null)
        {
            if (allowLocked) return exactIdBlocked;
            blockedMatch = exactIdBlocked;
            return null;
        }

        // 2. Exact Name match (case-insensitive; reject disabled/locked unless allowLocked)
        LocationSettings.Location exactNameBlocked = null;
        foreach (var kv in locs)
        {
            var loc = kv.Value;
            if (loc != null && !loc.IsHideout &&
                string.Equals(loc.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (loc.Enabled && !loc.Locked) return loc;
                exactNameBlocked ??= loc;
            }
        }
        if (exactNameBlocked != null)
        {
            if (allowLocked) return exactNameBlocked;
            blockedMatch = exactNameBlocked;
            return null;
        }

        // 3. Fallback substring match on Id or Name (playable maps only: excludes develop, privatearea, suburbs, terminal, town)
        foreach (var kv in locs)
        {
            var loc = kv.Value;
            if (loc != null && !loc.IsHideout && loc.Enabled && !loc.Locked &&
                ((!string.IsNullOrEmpty(loc.Id) && loc.Id.IndexOf(lookup, StringComparison.OrdinalIgnoreCase) >= 0) ||
                 (!string.IsNullOrEmpty(loc.Name) && loc.Name.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0)))
            {
                return loc;
            }
        }

        return null;
    }

    private static EBotAmount ParseBotAmount(string raw, EBotAmount fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (string.Equals(s, "None", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "Off", StringComparison.OrdinalIgnoreCase))
        {
            return EBotAmount.NoBots;
        }
        if (Enum.TryParse<EBotAmount>(s, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        throw new ArgumentException($"Invalid bot_amount '{raw}'. Expected: {string.Join(", ", Enum.GetNames(typeof(EBotAmount)))}.");
    }

    private static EBotDifficulty ParseBotDifficulty(string raw, EBotDifficulty fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        // EFT's enum uses Medium rather than Normal; accept Normal as an alias.
        if (string.Equals(s, "Normal", StringComparison.OrdinalIgnoreCase))
        {
            return EBotDifficulty.Medium;
        }
        if (Enum.TryParse<EBotDifficulty>(s, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        throw new ArgumentException($"Invalid difficulty '{raw}'. Expected: {string.Join(", ", Enum.GetNames(typeof(EBotDifficulty)))} (or Normal).");
    }

    private static ESideType ParseSide(string raw, ESideType fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (string.Equals(s, "Scav", StringComparison.OrdinalIgnoreCase))
        {
            return ESideType.Savage;
        }
        if (Enum.TryParse<ESideType>(s, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        throw new ArgumentException($"Invalid side '{raw}'. Expected: Pmc, Savage (or Scav).");
    }

    private static EDateTime ParseDateTime(string raw, EDateTime fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (Enum.TryParse<EDateTime>(s, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        throw new ArgumentException($"Invalid time '{raw}'. Expected: CURR, PAST.");
    }
}
