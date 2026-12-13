using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Core;

/// <summary>
/// Persists a compact 20-session history (`session_history.jsonl`, ~5 KB) so when a player installs
/// a batch of new/updated mods and something breaks, SUMMARY.md and REPORT.html immediately list
/// every mod added, updated, or removed and every modified .cfg file since the last clean session.
/// </summary>
internal sealed class SessionHistoryStore
{
    private const int MaxEntries = 20;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerSettings SnakeSettings = new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() },
        NullValueHandling = NullValueHandling.Ignore
    };

    private readonly string _historyPath;
    private SessionHistoryEntry _current;
    internal SessionDeltaSummary DeltaSinceLastClean { get; private set; }

    internal SessionHistoryStore(string pluginDir)
    {
        _historyPath = Path.Combine(pluginDir, "session_history.jsonl");
    }

    internal void InitializeOnStartup(string eftVersion)
    {
        try
        {
            var prior = LoadEntries();
            _current = new SessionHistoryEntry
            {
                SessionId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"),
                Utc = DateTime.UtcNow.ToString("O"),
                CleanExit = false,
                EftVersion = eftVersion ?? string.Empty,
                SptVersion = "4.1.6",
                ModVersions = CollectLoadedModVersions(),
                ConfigHashes = CollectConfigHashes()
            };

            // Compare against most recent clean session (falling back to immediately preceding session)
            var baseline = prior.LastOrDefault(e => e.CleanExit) ?? prior.LastOrDefault();
            if (baseline != null)
                DeltaSinceLastClean = ComputeDelta(baseline, _current);

            prior.Add(_current);
            if (prior.Count > MaxEntries) prior.RemoveRange(0, prior.Count - MaxEntries);
            SaveEntries(prior);
        }
        catch { }
    }

    internal void MarkCleanExit(double? fpsP50, long realErrors)
    {
        if (_current == null) return;
        try
        {
            _current.CleanExit = true;
            _current.FpsP50 = fpsP50;
            _current.RealErrorsCount = realErrors;
            var entries = LoadEntries();
            int idx = entries.FindIndex(e => e.SessionId == _current.SessionId);
            if (idx >= 0) entries[idx] = _current;
            else entries.Add(_current);
            if (entries.Count > MaxEntries) entries.RemoveRange(0, entries.Count - MaxEntries);
            SaveEntries(entries);
        }
        catch { }
    }

    private List<SessionHistoryEntry> LoadEntries()
    {
        var list = new List<SessionHistoryEntry>();
        if (!File.Exists(_historyPath)) return list;
        foreach (string line in File.ReadAllLines(_historyPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonConvert.DeserializeObject<SessionHistoryEntry>(line, SnakeSettings);
                if (item != null) list.Add(item);
            }
            catch { }
        }
        return list;
    }

    private void SaveEntries(List<SessionHistoryEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries)
            sb.AppendLine(JsonConvert.SerializeObject(e, Formatting.None, SnakeSettings));
        File.WriteAllText(_historyPath, sb.ToString(), Utf8NoBom);
    }

    private static Dictionary<string, string> CollectLoadedModVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var kv in Chainloader.PluginInfos)
            {
                var meta = kv.Value?.Metadata;
                if (meta != null && !string.IsNullOrEmpty(meta.GUID))
                    map[meta.GUID] = meta.Version?.ToString() ?? "0.0.0";
            }
        }
        catch { }
        return map;
    }

    private static Dictionary<string, string> CollectConfigHashes()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string cfgDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "config");
            if (!Directory.Exists(cfgDir)) return map;
            using var sha = SHA256.Create();
            foreach (string f in Directory.GetFiles(cfgDir, "*.cfg"))
            {
                string name = Path.GetFileName(f);
                if (name.IndexOf("odt.telemetry", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                byte[] hash = sha.ComputeHash(File.ReadAllBytes(f));
                map[name] = BitConverter.ToString(hash, 0, 4).Replace("-", "").ToLowerInvariant();
            }
        }
        catch { }
        return map;
    }

    internal static SessionDeltaSummary ComputeDelta(SessionHistoryEntry baseline, SessionHistoryEntry current)
    {
        var delta = new SessionDeltaSummary
        {
            BaselineSessionId = baseline.SessionId,
            BaselineUtc = baseline.Utc,
            BaselineWasClean = baseline.CleanExit
        };

        var oldMods = baseline.ModVersions ?? new Dictionary<string, string>();
        var newMods = current.ModVersions ?? new Dictionary<string, string>();
        foreach (var kv in newMods)
        {
            if (!oldMods.TryGetValue(kv.Key, out string prevVer))
                delta.AddedMods.Add($"{kv.Key} {kv.Value}");
            else if (!string.Equals(prevVer, kv.Value, StringComparison.Ordinal))
                delta.UpdatedMods.Add($"{kv.Key} ({prevVer} -> {kv.Value})");
        }
        foreach (var kv in oldMods)
        {
            if (!newMods.ContainsKey(kv.Key))
                delta.RemovedMods.Add($"{kv.Key} {kv.Value}");
        }

        var oldCfgs = baseline.ConfigHashes ?? new Dictionary<string, string>();
        var newCfgs = current.ConfigHashes ?? new Dictionary<string, string>();
        foreach (var kv in newCfgs)
        {
            if (!oldCfgs.TryGetValue(kv.Key, out string prevH) || !string.Equals(prevH, kv.Value, StringComparison.Ordinal))
                delta.ChangedConfigFiles.Add(kv.Key);
        }

        delta.AddedMods.Sort(StringComparer.OrdinalIgnoreCase);
        delta.UpdatedMods.Sort(StringComparer.OrdinalIgnoreCase);
        delta.RemovedMods.Sort(StringComparer.OrdinalIgnoreCase);
        delta.ChangedConfigFiles.Sort(StringComparer.OrdinalIgnoreCase);
        return delta;
    }
}
