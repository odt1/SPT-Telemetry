using System;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Bots;
using JsonType;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;

namespace OdtTelemetry.Domains;

internal sealed class MenuAutomationDomain : ITelemetryDomain
{
    public string Name => "menu";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterAction("menu", "start_raid", ActionStartRaid);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Menu domain has no 2Hz scalar updates.
    }

    public void OnShutdown()
    {
    }

    private object ActionStartRaid(JObject body)
    {
        if (Singleton<GameWorld>.Instantiated)
        {
            var gw = Singleton<GameWorld>.Instance;
            if (gw != null && gw is not HideoutGameWorld && gw.MainPlayer != null)
            {
                throw new InvalidOperationException("Already in an active raid. Call menu/leave_raid first.");
            }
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

        string locationQuery = body?.Value<string>("location");
        if (string.IsNullOrWhiteSpace(locationQuery))
        {
            throw new ArgumentException("menu/start_raid requires 'location' (e.g. 'tarkovstreets', 'bigmap', 'factory4_day', 'woods', 'shoreline', 'interchange', 'rezervbase', 'lighthouse', 'laboratory', 'sandbox').");
        }

        var location = ResolveLocation(session.LocationSettings, locationQuery);
        if (location == null)
        {
            var available = session.LocationSettings.locations.Values
                .Where(l => l != null && !l.IsHideout && !string.IsNullOrEmpty(l.Id))
                .Select(l => l.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            throw new ArgumentException($"Unknown location '{locationQuery}'. Available: {string.Join(", ", available)}");
        }

        EBotAmount botAmount = ParseBotAmount(body?.Value<string>("bot_amount"), EBotAmount.AsOnline);
        EBotDifficulty difficulty = ParseBotDifficulty(body?.Value<string>("difficulty"), EBotDifficulty.AsOnline);
        ESideType side = ParseSide(body?.Value<string>("side"), ESideType.Pmc);
        EDateTime selectedTime = ParseDateTime(body?.Value<string>("time"), EDateTime.CURR);
        bool bosses = body?.Value<bool?>("bosses") ?? (botAmount != EBotAmount.NoBots);
        bool? randomWeather = body?.Value<bool?>("random_weather");
        bool? randomTime = body?.Value<bool?>("random_time");
        int? hourOfDay = body?.Value<int?>("hour_of_day");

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

        app._menuOperation.IsInSession = true;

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
        Task matchingTask = app.OnReadyToStartMatchingAsync();
        matchingTask.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] menu/start_raid OnReadyToStartMatchingAsync faulted: {t.Exception}");
            }
        }, TaskScheduler.Default);

        return new
        {
            started = true,
            location = location.Id,
            location_name = location.Name,
            raid_mode = rs.RaidMode.ToString(),
            side = rs.Side.ToString(),
            time = rs.SelectedDateTime.ToString(),
            bot_amount = botAmount.ToString(),
            difficulty = difficulty.ToString(),
            bosses,
            random_weather = taw.IsRandomWeather,
            random_time = taw.IsRandomTime
        };
    }

    private static LocationSettings.Location ResolveLocation(LocationSettings settings, string query)
    {
        var values = settings.locations.Values;
        string trimmed = query.Trim();

        // 1. Exact Id match (case-insensitive)
        foreach (var loc in values)
        {
            if (loc != null && !loc.IsHideout && string.Equals(loc.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return loc;
            }
        }

        // 2. Exact Name match (case-insensitive)
        foreach (var loc in values)
        {
            if (loc != null && !loc.IsHideout && string.Equals(loc.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return loc;
            }
        }

        // 3. Substring Id match
        foreach (var loc in values)
        {
            if (loc != null && !loc.IsHideout && !string.IsNullOrEmpty(loc.Id) &&
                loc.Id.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0)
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
