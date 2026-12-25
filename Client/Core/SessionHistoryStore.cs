using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Unity.IL2CPP;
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

    private readonly string _historyPath;
    private readonly string _mutexName;
    private readonly object _fileLock = new();
    private volatile SessionHistoryEntry _current;
    private volatile SessionDeltaSummary _deltaSinceLastClean;
    private bool _cleanExitRequested;
    private double? _pendingCleanFpsP50;
    private long _pendingCleanRealErrors;
    internal SessionDeltaSummary DeltaSinceLastClean => _deltaSinceLastClean;

    internal SessionHistoryStore(string pluginDir)
    {
        _historyPath = Path.Combine(pluginDir, "session_history.jsonl");
        _mutexName = BuildMutexName(_historyPath);
    }

    private static string BuildMutexName(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            byte[] h = sha.ComputeHash(Utf8NoBom.GetBytes(Path.GetFullPath(path).ToLowerInvariant()));
            return "Local\\ODT_Telemetry_SessionHistory_" + BitConverter.ToString(h, 0, 8).Replace("-", "");
        }
        catch
        {
            return "Local\\ODT_Telemetry_SessionHistory";
        }
    }

    private void WithCrossProcessLock(Action action)
    {
        Mutex mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(false, _mutexName);
            try { acquired = mutex.WaitOne(2500); }
            catch (AbandonedMutexException) { acquired = true; }
            action();
        }
        finally
        {
            if (acquired && mutex != null)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            try { mutex?.Dispose(); } catch { }
        }
    }

    internal void InitializeOnStartup(string eftVersion)
    {
        // Snapshot Chainloader.PluginInfos on MainThread, then offload all disk I/O + SHA-256 hashing.
        Dictionary<string, string> modVersions = CollectLoadedModVersions();
        string sptVer = DetectSptVersion(modVersions);
        string cfgDir = string.Empty;
        try { cfgDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "config"); } catch { }
        string ver = eftVersion ?? string.Empty;
        int pid = Environment.ProcessId;
        string sessionId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}_p{pid}";
        string utc = DateTime.UtcNow.ToString("O");

        Task.Run(() =>
        {
            try
            {
                var configHashes = CollectConfigHashes(cfgDir);
                var entry = new SessionHistoryEntry
                {
                    SessionId = sessionId,
                    Pid = pid,
                    Utc = utc,
                    CleanExit = false,
                    EftVersion = ver,
                    SptVersion = sptVer,
                    ModVersions = modVersions,
                    ConfigHashes = configHashes
                };

                lock (_fileLock)
                {
                    if (_cleanExitRequested)
                    {
                        entry.CleanExit = true;
                        entry.FpsP50 = _pendingCleanFpsP50;
                        entry.RealErrorsCount = _pendingCleanRealErrors;
                    }
                    WithCrossProcessLock(() =>
                    {
                        var prior = LoadEntries();
                        var baseline = prior.LastOrDefault(e => e.CleanExit) ?? prior.LastOrDefault();
                        if (baseline != null)
                            _deltaSinceLastClean = ComputeDelta(baseline, entry);

                        _current = entry;
                        prior.Add(entry);
                        if (prior.Count > MaxEntries) prior.RemoveRange(0, prior.Count - MaxEntries);
                        SaveEntriesAtomic(prior);
                    });
                }
            }
            catch { }
        });
    }

    internal void MarkCleanExit(double? fpsP50, long realErrors)
    {
        try
        {
            lock (_fileLock)
            {
                _cleanExitRequested = true;
                _pendingCleanFpsP50 = fpsP50;
                _pendingCleanRealErrors = realErrors;
                var cur = _current;
                if (cur == null) return;
                cur.CleanExit = true;
                cur.FpsP50 = fpsP50;
                cur.RealErrorsCount = realErrors;
                WithCrossProcessLock(() =>
                {
                    var entries = LoadEntries();
                    int idx = entries.FindIndex(e => e.SessionId == cur.SessionId);
                    if (idx >= 0) entries[idx] = cur;
                    else entries.Add(cur);
                    if (entries.Count > MaxEntries) entries.RemoveRange(0, entries.Count - MaxEntries);
                    SaveEntriesAtomic(entries);
                });
            }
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
                var item = TelemetryJson.DeserializeSnake<SessionHistoryEntry>(line);
                if (item != null) list.Add(item);
            }
            catch { }
        }
        return list;
    }

    private void SaveEntriesAtomic(List<SessionHistoryEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries)
            sb.AppendLine(TelemetryJson.SerializeSnake(e));
        string tmp = $"{_historyPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
            RingRecorder.ReplaceFileAtomic(tmp, _historyPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static Dictionary<string, string> CollectLoadedModVersions()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins != null)
            {
                foreach (var kv in plugins)
                {
                    var meta = kv.Value?.Metadata;
                    if (meta != null && !string.IsNullOrEmpty(meta.GUID))
                        map[meta.GUID] = meta.Version?.ToString() ?? "0.0.0";
                }
            }
        }
        catch { }
        return map;
    }

    internal static string DetectSptVersion(Dictionary<string, string> modVersions)
    {
        if (modVersions != null)
        {
            string[] keys =
            {
                "com.sptushonka.core", "com.sptushonka.custom", "com.sptushonka.singleplayer", "com.sptushonka.debugging"
            };
            for (int i = 0; i < keys.Length; i++)
            {
                if (modVersions.TryGetValue(keys[i], out string v) && !string.IsNullOrWhiteSpace(v) && v != "0.0.0")
                    return v;
            }
        }
        return "5.0.x";
    }

    private static Dictionary<string, string> CollectConfigHashes(string cfgDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (string.IsNullOrEmpty(cfgDir) || !Directory.Exists(cfgDir)) return map;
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
