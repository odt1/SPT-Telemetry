using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using Comfort.Common;
using EFT;
using EFT.HealthSystem;
using EFT.Settings;
using EFT.Settings.Graphics;
using OdtTelemetry.Domains;
using SPTushonka.Reflection.Il2Cpp;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace OdtTelemetry.Core;

internal sealed class CapturedSnapshotItem
{
    public string Key { get; set; }
    public string FileName { get; set; }
    public object Data { get; set; }
    public double CaptureMs { get; set; }
    public string Error { get; set; }
}

internal sealed class BackgroundSnapshotTask
{
    public string Key { get; set; }
    public string FileName { get; set; }
    public Func<Dictionary<string, string>, object> Handler { get; set; }
    public Dictionary<string, string> Query { get; set; }
}

internal sealed class ReplayDiagnosticPayload
{
    public bool IncludeDiagnostics { get; set; }
    public bool IncludeLogs { get; set; }
    public bool ArchiveZip { get; set; }
    public bool ScrubZip { get; set; }
    public double CaptureMainThreadMs { get; set; }
    public string CapturedAtUtc { get; set; }
    public object Status { get; set; }
    public object SystemInfo { get; set; }
    public ScrubContext ScrubContext { get; set; }
    public List<CapturedSnapshotItem> Snapshots { get; } = new();
    public List<BackgroundSnapshotTask> BackgroundSnapshots { get; } = new();

    // Resolved on main thread so background I/O never touches Unity APIs.
    public string UnityPlayerLogPath { get; set; }
    public string UnityPlayerPrevLogPath { get; set; }
    public string BepInExLogPath { get; set; }
    public string GameRootPath { get; set; }

    // v2 session context
    public List<OdtTelemetry.Shared.Contracts.SessionHeartbeatRow> HeartbeatRows { get; set; }
    public OdtTelemetry.Shared.Contracts.SessionDeltaSummary SessionDelta { get; set; }
    public string PreviousSessionNote { get; set; }
}

// Captures comprehensive live diagnostics (status, system info, player state, all domain snapshots)
// on the main thread when F10 or POST /capture/flush runs, then serializes JSON and copies/tails
// Unity Player.log, BepInEx LogOutput.log, and EFT's latest Logs/log_*/*.log files on a background
// thread with FileShare.ReadWrite so gameplay is never stalled by disk I/O.
internal static class ReplaySnapshotBundler
{
    private const long MaxMainLogBytes = 4L * 1024L * 1024L;
    private const long MaxPrevLogBytes = 1L * 1024L * 1024L;
    private const long MaxEftLogsTotalBytes = 16L * 1024L * 1024L;
    private const long LogHeadPreserveBytes = 256L * 1024L;
    private const int MaxEftLogFiles = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(
        IntPtr process,
        out ProcessMemoryCountersEx ppsmemCounters,
        uint cb);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(
        IntPtr hProcess,
        out UIntPtr lpProcessAffinityMask,
        out UIntPtr lpSystemAffinityMask);

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly SemaphoreSlim WriteGate = new(2, 2);
    private static readonly object PendingWritesSync = new();
    private static readonly List<Task> PendingWrites = new();

    internal static RenderTexture[] SharedRenderTexturesForBundle;

    private static readonly (string SnapshotName, string FileName, Dictionary<string, string> Query, bool BackgroundSafe)[] DomainSnapshots =
    {
        ("errors", "errors.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("hangs", "hangs.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("il2cpp", "il2cpp.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("ue", "ue.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("session_raids", "session_raids.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("bots", "bots.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("mods", "mods.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), true),
        ("configs", "configs.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("harmony", "harmony.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("leaks", "leaks.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("mipstreaming", "mipstreaming.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fast"] = "true" }, false),
        ("culling", "culling.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fast"] = "true" }, false),
        ("memory", "memory.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false),
        ("shadows", "shadows.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fast"] = "true" }, false),
        ("scene", "scene.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fast"] = "true" }, false),
        ("ui", "ui.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false)
    };

    internal static ReplayDiagnosticPayload CaptureOnMainThread(
        TelemetryRegistry registry,
        Func<object> statusProvider,
        CaptureHandle handle,
        bool includeDiagnostics,
        bool includeLogs,
        bool archiveZip = false,
        bool scrubZip = true,
        List<OdtTelemetry.Shared.Contracts.SessionHeartbeatRow> heartbeatRows = null,
        OdtTelemetry.Shared.Contracts.SessionDeltaSummary sessionDelta = null,
        string previousSessionNote = null)
    {
        var totalSw = Stopwatch.StartNew();
        var scrubCtx = BuildScrubContextOnMainThread();
        var payload = new ReplayDiagnosticPayload
        {
            IncludeDiagnostics = includeDiagnostics,
            IncludeLogs = includeLogs,
            ArchiveZip = archiveZip,
            ScrubZip = scrubZip,
            ScrubContext = scrubCtx,
            CapturedAtUtc = DateTime.UtcNow.ToString("O"),
            HeartbeatRows = heartbeatRows,
            SessionDelta = sessionDelta,
            PreviousSessionNote = previousSessionNote
        };

        handle.DiagnosticsIncluded = includeDiagnostics;
        handle.LogsIncluded = includeLogs;
        handle.ArchiveIncluded = archiveZip;
        handle.ArchivePath = archiveZip ? ResolveArchiveZipPath(handle) : null;
        handle.ArchiveBytes = 0;
        handle.ManifestPath = Path.Combine(handle.Directory, "replay_manifest.json");
        handle.SnapshotsDir = includeDiagnostics ? Path.Combine(handle.Directory, "snapshots") : null;
        handle.LogsDir = includeLogs ? Path.Combine(handle.Directory, "logs") : null;

        // Always resolve GameRootPath so background server_mods inventory can run even if includeLogs is false.
        ResolveLogPathsOnMainThread(payload);

        if (includeDiagnostics)
        {
            try { CoreDomain.CapturePluginEnabledMapOnMainThread(); } catch { }
            try { payload.Status = statusProvider?.Invoke(); }
            catch (Exception ex) { payload.Status = new { error = ex.Message }; }

            try { payload.SystemInfo = BuildSystemInfo(scrubCtx); }
            catch (Exception ex) { payload.SystemInfo = new { error = ex.Message }; }

            CaptureCustomSnapshot(payload, "player_state", "player_state.json", BuildPlayerStateSnapshot);

            if (registry != null)
            {
                // Share a single Resources.FindObjectsOfTypeAll<RenderTexture>() scan across domains.
                try
                {
                    SharedRenderTexturesForBundle = Resources.FindObjectsOfTypeAll<RenderTexture>();
                }
                catch
                {
                    SharedRenderTexturesForBundle = null;
                }

                try
                {
                    for (int i = 0; i < DomainSnapshots.Length; i++)
                    {
                        var spec = DomainSnapshots[i];
                        if (!registry.TryGetSnapshot(spec.SnapshotName, out var handler)) continue;

                        if (spec.BackgroundSafe)
                        {
                            payload.BackgroundSnapshots.Add(new BackgroundSnapshotTask
                            {
                                Key = spec.SnapshotName,
                                FileName = spec.FileName,
                                Handler = handler,
                                Query = spec.Query
                            });
                            continue;
                        }

                        var sw = Stopwatch.StartNew();
                        try
                        {
                            object data = handler(spec.Query);
                            sw.Stop();
                            payload.Snapshots.Add(new CapturedSnapshotItem
                            {
                                Key = spec.SnapshotName,
                                FileName = spec.FileName,
                                Data = data,
                                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                            });
                        }
                        catch (Exception ex)
                        {
                            sw.Stop();
                            payload.Snapshots.Add(new CapturedSnapshotItem
                            {
                                Key = spec.SnapshotName,
                                FileName = spec.FileName,
                                Data = new { error = ex.Message, exception = ex.GetType().FullName },
                                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                                Error = ex.Message
                            });
                        }
                    }

                    // Sweep companion-mod external snapshots registered via TelemetryBus.RegisterSnapshot(...)
                    var builtInNames = new HashSet<string>(
                        DomainSnapshots.Select(s => s.SnapshotName),
                        StringComparer.OrdinalIgnoreCase);
                    var emptyQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string extName in TelemetryBus.GetRegisteredExternalSnapshotNames())
                    {
                        if (builtInNames.Contains(extName)) continue;
                        if (!registry.TryGetSnapshot(extName, out var extHandler)) continue;
                        string fileName = $"ext_{RingRecorder.SanitizeToken(extName)}.json";
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            object data = extHandler(emptyQuery);
                            sw.Stop();
                            payload.Snapshots.Add(new CapturedSnapshotItem
                            {
                                Key = $"ext_{extName}",
                                FileName = fileName,
                                Data = data,
                                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                            });
                        }
                        catch (Exception ex)
                        {
                            sw.Stop();
                            payload.Snapshots.Add(new CapturedSnapshotItem
                            {
                                Key = $"ext_{extName}",
                                FileName = fileName,
                                Data = new { error = ex.Message, exception = ex.GetType().FullName },
                                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                                Error = ex.Message
                            });
                        }
                    }
                }
                finally
                {
                    SharedRenderTexturesForBundle = null;
                }
            }
        }

        totalSw.Stop();
        payload.CaptureMainThreadMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 2);
        return payload;
    }

    internal static void WriteAllSync(CaptureHandle handle, FrameSample[] frames, ReplayDiagnosticPayload payload)
    {
        var writeSw = Stopwatch.StartNew();

        RingRecorder.WriteFramesCsv(handle.FramesCsvPath, frames ?? Array.Empty<FrameSample>());

        if (payload?.HeartbeatRows != null && payload.HeartbeatRows.Count > 0)
        {
            try
            {
                WriteTextAtomic(
                    Path.Combine(handle.Directory, "session_heartbeat.csv"),
                    SessionHeartbeatRing.FormatCsv(payload.HeartbeatRows));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing session_heartbeat.csv: {ex.Message}");
            }
        }

        string[] pendingEventLines = handle.PendingEventLines;
        if (pendingEventLines != null)
        {
            handle.PendingEventLines = null;
            try
            {
                EventBus.WriteLinesAtomic(handle.EventsJsonlPath, pendingEventLines);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing replay events.jsonl: {ex.Message}");
            }
        }

        var snapshotManifest = new List<object>();
        var serializedByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string statusJsonText = null;
        object serverModsInfo = null;

        if (payload != null && payload.IncludeDiagnostics)
        {
            // Run background-safe pure-CLR snapshots (mods FileVersionInfo + harmony reflection) off the Unity main thread.
            for (int i = 0; i < payload.BackgroundSnapshots.Count; i++)
            {
                var bg = payload.BackgroundSnapshots[i];
                var sw = Stopwatch.StartNew();
                try
                {
                    object data = bg.Handler(bg.Query);
                    sw.Stop();
                    payload.Snapshots.Add(new CapturedSnapshotItem
                    {
                        Key = bg.Key,
                        FileName = bg.FileName,
                        Data = data,
                        CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                    });
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    payload.Snapshots.Add(new CapturedSnapshotItem
                    {
                        Key = bg.Key,
                        FileName = bg.FileName,
                        Data = new { error = ex.Message, exception = ex.GetType().FullName },
                        CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                        Error = ex.Message
                    });
                }
            }

            // Read-only sibling server mods inventory (SPT/user/mods or SPT_Runtime/user/mods) on background thread.
            serverModsInfo = ScanSiblingServerMods(payload.GameRootPath);

            try
            {
                // Serialize SessionDeltaSummary with SnakeCaseLower so Host CaptureStore
                // (TelemetryJsonContext.Default.SessionDeltaSummary) reads every field cleanly.
                object sessionDeltaNode = payload.SessionDelta != null
                    ? TelemetryJson.FromObject(payload.SessionDelta, TelemetryJson.SnakeCaseOptions)
                    : null;
                statusJsonText = SerializeIndented(new
                {
                    captured_at_utc = payload.CapturedAtUtc,
                    status = payload.Status,
                    system = payload.SystemInfo,
                    server_mods = serverModsInfo,
                    session_delta = sessionDeltaNode
                });
                WriteTextAtomic(Path.Combine(handle.Directory, "status.json"), statusJsonText);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing replay status.json: {ex.Message}");
            }

            string snapsDir = handle.SnapshotsDir ?? Path.Combine(handle.Directory, "snapshots");
            Directory.CreateDirectory(snapsDir);

            for (int i = 0; i < payload.Snapshots.Count; i++)
            {
                var item = payload.Snapshots[i];
                string destPath = Path.Combine(snapsDir, item.FileName);
                try
                {
                    string json = SerializeIndented(item.Data);
                    WriteTextAtomic(destPath, json);
                    serializedByKey[item.Key] = json;
                    // Also emit compact configs_changed.json sidecar for legacy readers
                    if (string.Equals(item.Key, "configs", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var fullCfg = TelemetryJson.ParseObject(json);
                            if (fullCfg.GetArray("entries") is JsonArray allEnt)
                            {
                                var changedOnly = new JsonArray();
                                foreach (var e in allEnt)
                                {
                                    if (e is JsonObject eo && eo.GetBool("changed") == true)
                                        changedOnly.Add(eo.DeepClone());
                                }
                                var sidecar = new JsonObject
                                {
                                    ["count"] = changedOnly.Count,
                                    ["filters"] = new JsonObject { ["changed_only"] = true },
                                    ["entries"] = changedOnly
                                };
                                WriteTextAtomic(Path.Combine(snapsDir, "configs_changed.json"), sidecar.ToJsonString(TelemetryJson.IndentedOptions));
                            }
                        }
                        catch { }
                    }
                    snapshotManifest.Add(new
                    {
                        domain = item.Key,
                        file = "snapshots/" + item.FileName,
                        ok = item.Error == null,
                        capture_ms = item.CaptureMs,
                        bytes = Utf8NoBom.GetByteCount(json),
                        error = item.Error
                    });
                }
                catch (Exception ex)
                {
                    snapshotManifest.Add(new
                    {
                        domain = item.Key,
                        file = "snapshots/" + item.FileName,
                        ok = false,
                        capture_ms = item.CaptureMs,
                        bytes = 0,
                        error = ex.Message
                    });
                }
            }
        }

        object logsSummary = null;
        if (payload != null && payload.IncludeLogs)
        {
            logsSummary = HarvestDebugLogs(handle, payload);
        }

        writeSw.Stop();

        object frameStatsObj = ComputeFrameStats(frames);
        object triageObj = BuildTriageSummary(serializedByKey, statusJsonText);

        try
        {
            bool archiveRequested = payload?.ArchiveZip ?? false;
            bool scrubRequested = payload?.ScrubZip ?? true;
            string archiveFileName = archiveRequested && !string.IsNullOrEmpty(handle.Id)
                ? handle.Id + ".zip"
                : null;
            var manifest = new
            {
                capture_id = handle.Id,
                tag = handle.Tag,
                captured_at_utc = payload?.CapturedAtUtc ?? DateTime.UtcNow.ToString("O"),
                qpc_start = handle.StartQpc,
                qpc_stop = handle.StopQpc,
                qpc_freq = QpcClock.Frequency,
                frame_count = handle.FrameCount,
                capture_main_thread_ms = payload?.CaptureMainThreadMs ?? 0.0,
                write_background_ms = Math.Round(writeSw.Elapsed.TotalMilliseconds, 2),
                diagnostics_included = payload?.IncludeDiagnostics ?? false,
                logs_included = payload?.IncludeLogs ?? false,
                archive_requested = archiveRequested,
                archive_file = archiveFileName,
                zip_scrubbed = archiveRequested && scrubRequested,
                frame_stats = frameStatsObj,
                triage = triageObj,
                snapshots = snapshotManifest,
                logs = logsSummary
            };
            WriteTextAtomic(
                handle.ManifestPath ?? Path.Combine(handle.Directory, "replay_manifest.json"),
                SerializeIndented(manifest));
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing replay_manifest.json: {ex.Message}");
        }

        try
        {
            var bundleSummary = BundleSummaryBuilder.BuildForReplay(
                handle,
                payload,
                frames,
                statusJsonText,
                serializedByKey,
                payload?.HeartbeatRows,
                payload?.SessionDelta,
                payload?.PreviousSessionNote);

            string summaryMd = BundleSummaryBuilder.RenderSummaryMarkdown(bundleSummary);
            WriteTextAtomic(Path.Combine(handle.Directory, "SUMMARY.md"), summaryMd);

            string reportHtml = BundleSummaryBuilder.RenderReportHtml(
                bundleSummary,
                payload?.ScrubZip ?? true,
                payload?.ScrubContext);
            WriteTextAtomic(Path.Combine(handle.Directory, "REPORT.html"), reportHtml);
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing SUMMARY.md / REPORT.html: {ex.Message}");
        }

        if (payload != null && payload.ArchiveZip)
        {
            CreateReplayZipArchive(handle, payload.ScrubZip, payload.ScrubContext);
        }
    }

    internal static string ResolveArchiveZipPath(CaptureHandle handle)
    {
        if (handle == null || string.IsNullOrWhiteSpace(handle.Directory)) return null;
        string trimmed = handle.Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(trimmed);
        string name = !string.IsNullOrWhiteSpace(handle.Id) ? handle.Id : Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(name)) return null;
        return Path.Combine(parent, name + ".zip");
    }

    internal static void CreateReplayZipArchive(CaptureHandle handle, bool scrubText = false, ScrubContext scrubCtx = null)
    {
        if (handle == null || string.IsNullOrWhiteSpace(handle.Directory) || !Directory.Exists(handle.Directory))
        {
            if (handle != null)
            {
                handle.ArchiveIncluded = false;
                handle.ArchivePath = null;
                handle.ArchiveBytes = 0;
            }
            return;
        }

        string zipPath = !string.IsNullOrWhiteSpace(handle.ArchivePath)
            ? handle.ArchivePath
            : ResolveArchiveZipPath(handle);
        if (string.IsNullOrWhiteSpace(zipPath))
        {
            handle.ArchiveIncluded = false;
            handle.ArchivePath = null;
            handle.ArchiveBytes = 0;
            return;
        }

        string tmpPath = zipPath + ".tmp";
        var zipSw = Stopwatch.StartNew();
        try
        {
            string sourceRoot = Path.GetFullPath(handle.Directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rootPrefix = sourceRoot + Path.DirectorySeparatorChar;
            string[] files = Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            string zipDir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(zipDir))
            {
                Directory.CreateDirectory(zipDir);
            }

            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Utf8NoBom))
            {
                for (int i = 0; i < files.Length; i++)
                {
                    string fullFile = Path.GetFullPath(files[i]);
                    if (fullFile.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!fullFile.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                    // ZIP spec requires forward-slash '/' separators regardless of host OS.
                    string relPath = fullFile.Substring(rootPrefix.Length)
                        .Replace(Path.DirectorySeparatorChar, '/')
                        .Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(relPath)) continue;

                    var entry = archive.CreateEntry(relPath, System.IO.Compression.CompressionLevel.Optimal);
                    using var entryStream = entry.Open();

                    // REPORT.html already scrubs its embedded JSON payload with isJson: true in
                    // BundleSummaryBuilder.RenderReportHtml; avoid re-scrubbing raw HTML/JS markup.
                    bool skipHtmlRescrub = string.Equals(relPath, "REPORT.html", StringComparison.OrdinalIgnoreCase);
                    if (scrubText && !skipHtmlRescrub && PrivacyScrubber.IsScrubbableFileExtension(relPath))
                    {
                        bool isJsonFile = relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                            || relPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
                        bool isLineStreamable = relPath.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                            || relPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                            || relPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                            || relPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);

                        if (isLineStreamable)
                        {
                            using var srcStream = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var reader = new StreamReader(srcStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
                            using var writer = new StreamWriter(entryStream, Utf8NoBom, bufferSize: 16384, leaveOpen: true);
                            writer.NewLine = "\n";
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                writer.WriteLine(PrivacyScrubber.ScrubText(line, scrubCtx, isJson: isJsonFile));
                            }
                        }
                        else
                        {
                            string content;
                            using (var srcStream = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var reader = new StreamReader(srcStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                            {
                                content = reader.ReadToEnd();
                            }

                            if (relPath.EndsWith("configs_changed.json", StringComparison.OrdinalIgnoreCase) ||
                                relPath.EndsWith("configs.json", StringComparison.OrdinalIgnoreCase))
                            {
                                content = ScrubSensitiveConfigJson(content);
                            }

                            string scrubbed = PrivacyScrubber.ScrubText(content, scrubCtx, isJson: isJsonFile);
                            using var writer = new StreamWriter(entryStream, Utf8NoBom, bufferSize: 16384, leaveOpen: true);
                            writer.Write(scrubbed);
                        }
                    }
                    else
                    {
                        using var srcStream = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        srcStream.CopyTo(entryStream);
                    }
                }
            }

            RingRecorder.ReplaceFileAtomic(tmpPath, zipPath);

            zipSw.Stop();
            long bytes = new FileInfo(zipPath).Length;
            handle.ArchivePath = zipPath;
            handle.ArchiveBytes = bytes;
            handle.ArchiveIncluded = true;
            Plugin.Log?.LogInfo(
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "[ODT-Telemetry] Archived replay -> {0} ({1:0.0} KB in {2:0} ms)",
                    zipPath,
                    bytes / 1024.0,
                    zipSw.Elapsed.TotalMilliseconds));
        }
        catch (Exception ex)
        {
            handle.ArchiveIncluded = false;
            handle.ArchivePath = null;
            handle.ArchiveBytes = 0;
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed archiving replay folder '{handle.Directory}' to zip: {ex.Message}");
        }
    }

    internal static Task WriteAllAsync(CaptureHandle handle, FrameSample[] frames, ReplayDiagnosticPayload payload)
    {
        Task task = Task.Run(() =>
        {
            WriteGate.Wait();
            try
            {
                WriteAllSync(handle, frames, payload);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] Failed writing replay bundle ({handle?.Directory}): {ex.Message}");
            }
            finally
            {
                WriteGate.Release();
            }
        });

        lock (PendingWritesSync)
        {
            PendingWrites.Add(task);
        }
        _ = task.ContinueWith(
            t =>
            {
                lock (PendingWritesSync)
                {
                    PendingWrites.Remove(t);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return task;
    }

    internal static void WaitForPendingWrites(int timeoutMs)
    {
        Task[] snapshot;
        lock (PendingWritesSync)
        {
            if (PendingWrites.Count == 0) return;
            snapshot = PendingWrites.ToArray();
        }
        try
        {
            Task.WaitAll(snapshot, Math.Max(0, timeoutMs));
        }
        catch
        {
            // Individual write tasks log their own errors; avoid throwing during shutdown.
        }
    }

    private static void CaptureCustomSnapshot(ReplayDiagnosticPayload payload, string key, string fileName, Func<object> factory)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            object data = factory();
            sw.Stop();
            payload.Snapshots.Add(new CapturedSnapshotItem
            {
                Key = key,
                FileName = fileName,
                Data = data,
                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            payload.Snapshots.Add(new CapturedSnapshotItem
            {
                Key = key,
                FileName = fileName,
                Data = new { error = ex.Message, exception = ex.GetType().FullName },
                CaptureMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Error = ex.Message
            });
        }
    }

    private static void ResolveLogPathsOnMainThread(ReplayDiagnosticPayload payload)
    {
        string playerLog = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Application.consoleLogPath))
            {
                playerLog = Application.consoleLogPath;
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(playerLog))
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                playerLog = Path.Combine(userProfile, "AppData", "LocalLow", "Battlestate Games", "EscapeFromTarkov", "Player.log");
            }
        }

        payload.UnityPlayerLogPath = playerLog;
        if (!string.IsNullOrWhiteSpace(playerLog))
        {
            string dir = Path.GetDirectoryName(playerLog);
            if (!string.IsNullOrEmpty(dir))
            {
                payload.UnityPlayerPrevLogPath = Path.Combine(dir, "Player-prev.log");
            }
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(BepInEx.Paths.BepInExRootPath))
            {
                payload.BepInExLogPath = Path.Combine(BepInEx.Paths.BepInExRootPath, "LogOutput.log");
            }
        }
        catch { }

        try
        {
            payload.GameRootPath = BepInEx.Paths.GameRootPath;
        }
        catch { }
    }

    internal static ScrubContext BuildScrubContextOnMainThread()
    {
        string userProfile = null;
        string gameRoot = null;
        string profileId = null;
        string profileName = null;
        string machineName = null;

        try { userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } catch { }
        try { gameRoot = BepInEx.Paths.GameRootPath; } catch { }
        try { machineName = Environment.MachineName; } catch { }
        try
        {
            if (TarkovApplication.Exist(out var app) && app != null && app.Session != null && app.Session.Profile != null)
            {
                profileId = app.Session.Profile.Id;
                profileName = app.Session.Profile.Nickname;
            }
            else if (Singleton<GameWorld>.Instantiated)
            {
                var gw = Singleton<GameWorld>.Instance;
                var mp = gw != null ? gw.MainPlayer : null;
                if (mp != null && mp.Profile != null)
                {
                    profileId = mp.Profile.Id;
                    profileName = mp.Profile.Nickname;
                }
            }
        }
        catch { }

        return new ScrubContext
        {
            UserProfileDir = userProfile,
            GameRootDir = gameRoot,
            ProfileId = profileId,
            ProfileNickname = profileName,
            MachineName = machineName
        };
    }

    private static string ScrubSensitiveConfigJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return rawJson;
        try
        {
            var root = TelemetryJson.ParseObject(rawJson);
            var entries = root.GetArray("entries");
            if (entries == null) return rawJson;
            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] is not JsonObject e) continue;
                string section = e.GetString("section");
                string key = e.GetString("key");
                if (!PrivacyScrubber.IsSensitiveConfigKey(section, key)) continue;

                if (e["value"] != null)
                {
                    string val = e.GetString("value");
                    string scrubbed = PrivacyScrubber.ScrubConfigValue(section, key, val);
                    if (!string.Equals(val, scrubbed, StringComparison.Ordinal))
                    {
                        e["value"] = scrubbed;
                        changed = true;
                    }
                }

                if (e["default_value"] != null)
                {
                    string defVal = e.GetString("default_value");
                    string scrubbedDef = PrivacyScrubber.ScrubConfigValue(section, key, defVal);
                    if (!string.Equals(defVal, scrubbedDef, StringComparison.Ordinal))
                    {
                        e["default_value"] = scrubbedDef;
                        changed = true;
                    }
                }
            }
            return changed ? root.ToJsonString(TelemetryJson.IndentedOptions) : rawJson;
        }
        catch
        {
            return rawJson;
        }
    }

    internal static void QueryProcessMemoryBytes(out long workingSet, out long privateMem)
    {
        workingSet = 0;
        privateMem = 0;
        // Query Win32 directly first (zero managed Process allocations; Unity's Mono
        // Process.WorkingSet64 / PrivateMemorySize64 return 0 anyway).
        try
        {
            var pmc = new ProcessMemoryCountersEx
            {
                cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>()
            };
            if (K32GetProcessMemoryInfo(GetCurrentProcess(), out pmc, pmc.cb))
            {
                workingSet = (long)pmc.WorkingSetSize.ToUInt64();
                privateMem = (long)pmc.PrivateUsage.ToUInt64();
                if (workingSet > 0 && privateMem > 0) return;
            }
        }
        catch { }

        if (workingSet <= 0 || privateMem <= 0)
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                if (workingSet <= 0) workingSet = proc.WorkingSet64;
                if (privateMem <= 0) privateMem = proc.PrivateMemorySize64;
            }
            catch { }
        }
    }

    private static object BuildSystemInfo(ScrubContext scrubCtx)
    {
        QueryProcessMemoryBytes(out long workingSet, out long privateMem);
        int pid = 0;
        try
        {
            using var proc = Process.GetCurrentProcess();
            pid = proc.Id;
        }
        catch { }

        const double mb = 1024.0 * 1024.0;
        double? sysAvailMb = null;
        double? commitLimitMb = null;
        double? commitAvailMb = null;
        double? commitChargeMb = null;
        double? pagefileTotalMb = null;
        uint? memLoadPct = null;
        try
        {
            var ms = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                memLoadPct = ms.dwMemoryLoad;
                sysAvailMb = Math.Round(ms.ullAvailPhys / mb, 2);
                commitLimitMb = Math.Round(ms.ullTotalPageFile / mb, 2);
                commitAvailMb = Math.Round(ms.ullAvailPageFile / mb, 2);
                commitChargeMb = Math.Round((ms.ullTotalPageFile - ms.ullAvailPageFile) / mb, 2);
                ulong pfBytes = ms.ullTotalPageFile > ms.ullTotalPhys ? ms.ullTotalPageFile - ms.ullTotalPhys : 0UL;
                pagefileTotalMb = Math.Round(pfBytes / mb, 2);
            }
        }
        catch { }

        double? dxgiVramUsageMb = null;
        double? dxgiVramBudgetMb = null;
        double? dxgiVramNonlocalUsageMb = null;
        double? dxgiVramNonlocalBudgetMb = null;
        if (HangWatchdog.TryQueryVramInfo(out double lu, out double lb, out double nlu, out double nlb))
        {
            dxgiVramUsageMb = lu;
            dxgiVramBudgetMb = lb;
            dxgiVramNonlocalUsageMb = nlu;
            dxgiVramNonlocalBudgetMb = nlb;
        }

        object gpuLive = null;
        if (HangWatchdog.TryQueryGpuInfo(out var gpuInfo))
        {
            gpuLive = new
            {
                gpu_util_pct = gpuInfo.HasUtil ? (int?)gpuInfo.GpuUtilPct : null,
                mem_util_pct = gpuInfo.HasUtil ? (int?)gpuInfo.MemUtilPct : null,
                gpu_clock_mhz = gpuInfo.HasGfxClock ? (int?)gpuInfo.GpuClockMhz : null,
                mem_clock_mhz = gpuInfo.HasMemClock ? (int?)gpuInfo.MemClockMhz : null,
                temp_c = gpuInfo.HasTemp ? (int?)gpuInfo.TempC : null,
                power_w = gpuInfo.HasPower ? (double?)gpuInfo.PowerW : null,
                throttle_reasons = gpuInfo.HasThrottle ? (ulong?)gpuInfo.ThrottleReasons : null,
                throttle_labels = gpuInfo.HasThrottle ? HangWatchdog.FormatThrottleReasons(gpuInfo.ThrottleReasons) : Array.Empty<string>()
            };
        }

        object cpuAffinity = BuildCpuAffinityInfo();
        Dictionary<string, string> bootConfig = ReadBootConfig(scrubCtx);

        string[] cmdArgs = Array.Empty<string>();
        try
        {
            cmdArgs = PrivacyScrubber.ScrubCommandLineArgs(Environment.GetCommandLineArgs(), scrubCtx);
        }
        catch { }

        bool isHeadless = Il2CppSymbolResolver.IsHeadlessRuntime();
        string qualityName = null;
        try
        {
            int ql = QualitySettings.GetQualityLevel();
            string[] names = QualitySettings.names;
            if (names != null && ql >= 0 && ql < names.Length) qualityName = names[ql];
        }
        catch { }

        object eftGraphics = null;
        try
        {
            if (Singleton<SettingsManager>.Instantiated)
            {
                var g = Singleton<SettingsManager>.Instance?.Graphics?.Settings;
                if (g != null)
                {
                    var gq = g.GraphicsQuality?.Value;
                    eftGraphics = new
                    {
                        graphics_quality = (gq != null && gq.HasValue) ? (int?)gq.Value : null,
                        texture_quality = g.TextureQuality?.Value,
                        shadows_quality = g.ShadowsQuality?.Value,
                        clouds_quality = g.CloudsQuality?.Value.ToString(),
                        sd_mode = g.SDMode?.Value,
                        sd_tarkov_streets = g.SdTarkovStreets?.Value,
                        vsync = g.VSync?.Value,
                        lobby_fps_limit = g.LobbyFramerate?.Value,
                        game_fps_limit = g.GameFramerate?.Value,
                        disable_game_fps_limit = g.DisableGameFramerateLimit?.Value,
                        super_sampling = g.SuperSampling?.Value.ToString(),
                        anisotropic_filtering = g.AnisotropicFiltering?.Value.ToString(),
                        overall_visibility = g.OverallVisibility?.Value,
                        lod_bias = g.LodBias?.Value,
                        mip_streaming_buffer_size = g.MipStreamingBufferSize?.Value,
                        mip_streaming_io_count = g.MipStreamingIOCount?.Value,
                        ssao = g.Ssao?.Value.ToString(),
                        ssr = g.SSR?.Value.ToString(),
                        anti_aliasing = g.AntiAliasing?.Value.ToString(),
                        nvidia_reflex = g.NVidiaReflex?.Value.ToString(),
                        high_quality_fog = g.HighQualityFog?.Value,
                        grass_shadow = g.GrassShadow?.Value,
                        area_lights_instancing = g.AreaLightsInstancing?.Value,
                        high_quality_color = g.HighQualityColor?.Value,
                        volumetric_light = g.VolumetricLight?.Value.ToString(),
                        dlss_mode = g.DLSSMode?.Value.ToString(),
                        dlss_preset = g.DLSSPreset?.Value.ToString(),
                        fsr2_mode = g.FSR2Mode?.Value.ToString(),
                        fsr3_mode = g.FSR3Mode?.Value.ToString()
                    };
                }
            }
        }
        catch { }

        object eftGame = null;
        try
        {
            if (Singleton<SettingsManager>.Instantiated)
            {
                var gs = Singleton<SettingsManager>.Instance?.Game?.Settings;
                if (gs != null)
                {
                    eftGame = new
                    {
                        auto_empty_working_set = gs.AutoEmptyWorkingSet?.Value,
                        set_affinity_to_logical_cores = gs.SetAffinityToLogicalCores?.Value,
                        field_of_view = gs.FieldOfView?.Value,
                        auto_vaulting_mode = gs.AutoVaultingMode?.Value.ToString()
                    };
                }
            }
        }
        catch { }

        string wineProton = HangWatchdog.QueryWineProtonString();

        return new
        {
            pid,
            is_headless = isHeadless,
            wine_proton = string.IsNullOrEmpty(wineProton) ? null : wineProton,
            command_line_args = cmdArgs,
            boot_config = bootConfig,
            cpu_affinity = cpuAffinity,
            gpu_live = gpuLive,
            uptime_sec = Math.Round(Time.realtimeSinceStartup, 2),
            frame = Time.frameCount,
            app_version = Plugin.GetAppVersion(),
            unity_version = Application.unityVersion,
            os = SystemInfo.operatingSystem,
            cpu = SystemInfo.processorType,
            cpu_cores = SystemInfo.processorCount,
            system_ram_mb = SystemInfo.systemMemorySize,
            gpu = SystemInfo.graphicsDeviceName,
            gpu_vram_mb = SystemInfo.graphicsMemorySize,
            gpu_api = Il2CppSymbolResolver.GetEffectiveGpuApiString(),
            gpu_driver = SystemInfo.graphicsDeviceVersion,
            display = new
            {
                width = Screen.width,
                height = Screen.height,
                fullscreen_mode = Screen.fullScreenMode.ToString(),
                refresh_hz = Math.Round(Screen.currentResolution.refreshRateRatio.value, 2),
                quality_level = qualityName,
                vsync_count = QualitySettings.vSyncCount,
                target_frame_rate = Application.targetFrameRate
            },
            eft_graphics = eftGraphics,
            eft_game = eftGame,
            memory = new
            {
                process_working_set_mb = Math.Round(workingSet / mb, 2),
                process_private_mb = Math.Round(privateMem / mb, 2),
                system_memory_load_pct = memLoadPct,
                system_ram_avail_mb = sysAvailMb,
                pagefile_total_mb = pagefileTotalMb,
                commit_limit_mb = commitLimitMb,
                commit_avail_mb = commitAvailMb,
                commit_charge_mb = commitChargeMb,
                dxgi_vram_usage_mb = dxgiVramUsageMb,
                dxgi_vram_budget_mb = dxgiVramBudgetMb,
                dxgi_vram_nonlocal_usage_mb = dxgiVramNonlocalUsageMb,
                dxgi_vram_nonlocal_budget_mb = dxgiVramNonlocalBudgetMb,
                unity_total_allocated_mb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / mb, 2),
                unity_total_reserved_mb = Math.Round(Profiler.GetTotalReservedMemoryLong() / mb, 2),
                mono_used_mb = Math.Round(Il2CppSymbolResolver.GetBoehmUsedMb(), 2),
                mono_heap_mb = Math.Round(Il2CppSymbolResolver.GetBoehmHeapMb(), 2),
                boehm_used_mb = Math.Round(Il2CppSymbolResolver.GetBoehmUsedMb(), 2),
                boehm_heap_mb = Math.Round(Il2CppSymbolResolver.GetBoehmHeapMb(), 2),
                gc_total_mb = Math.Round(GC.GetTotalMemory(false) / mb, 2),
                coreclr_heap_mb = Math.Round(GC.GetTotalMemory(false) / mb, 2),
                gc_mode = GarbageCollector.GCMode.ToString(),
                gc_incremental = GarbageCollector.isIncremental,
                gc_gen0_count = GC.CollectionCount(0),
                gc_gen1_count = GC.CollectionCount(1),
                gc_gen2_count = GC.CollectionCount(2)
            }
        };
    }

    private static int PopCountU64(ulong v)
    {
        int c = 0;
        while (v != 0UL) { v &= v - 1UL; c++; }
        return c;
    }

    private static object BuildCpuAffinityInfo()
    {
        string procMaskHex = null;
        string sysMaskHex = null;
        int? activeCores = null;
        int? totalCores = null;
        try
        {
            if (GetProcessAffinityMask(GetCurrentProcess(), out UIntPtr pm, out UIntPtr sm))
            {
                ulong p = pm.ToUInt64();
                ulong s = sm.ToUInt64();
                procMaskHex = $"0x{p:X}";
                sysMaskHex = $"0x{s:X}";
                activeCores = PopCountU64(p);
                totalCores = PopCountU64(s);
            }
        }
        catch { }

        bool? eftOnlyPhys = null;
        try
        {
            if (Singleton<SettingsManager>.Instantiated)
            {
                eftOnlyPhys = Singleton<SettingsManager>.Instance?.Game?.Settings?.SetAffinityToLogicalCores?.Value;
            }
        }
        catch { }

        return new
        {
            process_mask_hex = procMaskHex,
            system_mask_hex = sysMaskHex,
            active_logical_cores = activeCores,
            total_logical_cores = totalCores,
            eft_only_physical_cores_setting = eftOnlyPhys
        };
    }

    private static Dictionary<string, string> ReadBootConfig(ScrubContext scrubCtx)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string dataPath = Application.dataPath;
            if (string.IsNullOrWhiteSpace(dataPath)) return result;
            string bootPath = Path.Combine(dataPath, "boot.config");
            if (!File.Exists(bootPath)) return result;

            foreach (string rawLine in File.ReadLines(bootPath))
            {
                if (result.Count >= 64) break;
                string line = rawLine?.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (string.IsNullOrEmpty(k)) continue;
                result[k] = PrivacyScrubber.ScrubText(v, scrubCtx, isJson: false);
            }
        }
        catch { }
        return result;
    }

    internal static object BuildPlayerStateSnapshot()
    {
        var loadedScenes = new List<object>();
        int sceneCount = SceneManager.sceneCount;
        for (int i = 0; i < sceneCount; i++)
        {
            var sc = SceneManager.GetSceneAt(i);
            loadedScenes.Add(new
            {
                name = sc.name,
                loaded = sc.isLoaded,
                active = sc == SceneManager.GetActiveScene(),
                root_count = sc.isLoaded ? sc.rootCount : 0
            });
        }

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inHideout = gw != null && gw.TryCast<HideoutGameWorld>() != null;
        Player mp = gw != null ? gw.MainPlayer : null;
        bool inRaid = Il2CppSymbolResolver.IsGameWorldInRaid(gw);

        object mainPlayerDto = null;
        if (mp != null)
        {
            Vector3 pos = mp.Position;
            Vector2 rot = mp.Rotation;
            var hc = mp.HealthController;

            var bodyParts = new Dictionary<string, object>(StringComparer.Ordinal);
            if (hc != null)
            {
                EBodyPart[] parts =
                {
                    EBodyPart.Head, EBodyPart.Chest, EBodyPart.Stomach,
                    EBodyPart.LeftArm, EBodyPart.RightArm, EBodyPart.LeftLeg, EBodyPart.RightLeg
                };
                for (int i = 0; i < parts.Length; i++)
                {
                    try
                    {
                        var val = hc.GetBodyPartHealth(parts[i], rounded: false);
                        bodyParts[parts[i].ToString()] = new
                        {
                            current = Math.Round(val.Current, 1),
                            maximum = Math.Round(val.Maximum, 1)
                        };
                    }
                    catch { }
                }
            }

            string handsType = null;
            string heldName = null;
            string heldTpl = null;
            try
            {
                var hands = mp.HandsController;
                if (hands != null)
                {
                    handsType = hands.GetType().Name;
                    var item = hands.Item;
                    if (item != null)
                    {
                        heldName = !string.IsNullOrEmpty(item.Template?._name) ? item.Template._name : item.ShortName;
                        heldTpl = item.TemplateId.ToString();
                    }
                }
            }
            catch { }

            string moveState = null;
            float? poseLevel = null;
            bool? isProne = null;
            try
            {
                var mc = mp.MovementContext;
                if (mc != null)
                {
                    moveState = mc.CurrentState?.Name.ToString();
                    poseLevel = (float)Math.Round(mc.PoseLevel, 3);
                    isProne = mc.IsInPronePose;
                }
            }
            catch { }

            string lastAggressor = null;
            try { lastAggressor = mp.LastAggressor?.Profile?.Nickname; } catch { }

            mainPlayerDto = new
            {
                name = mp.Profile?.Nickname,
                profile_id = mp.ProfileId,
                side = mp.Profile?.Info?.Side.ToString(),
                is_alive = hc != null ? (bool?)hc.IsAlive : null,
                pos = new { x = Math.Round(pos.x, 3), y = Math.Round(pos.y, 3), z = Math.Round(pos.z, 3) },
                rot = new { yaw = Math.Round(rot.x, 2), pitch = Math.Round(rot.y, 2) },
                movement_state = moveState,
                pose_level = poseLevel,
                is_in_prone = isProne,
                environment = mp.Environment.ToString(),
                hands_controller = handsType,
                held_item_name = heldName,
                held_item_tpl = heldTpl,
                is_aiming = mp.ProceduralWeaponAnimation != null && mp.ProceduralWeaponAnimation.IsAiming,
                body_parts = bodyParts,
                last_damage_type = mp.LastDamageType.ToString(),
                last_damaged_body_part = mp.LastDamagedBodyPart.ToString(),
                last_aggressor = lastAggressor
            };
        }

        var syncProc = gw?.SynchronizableObjectLogicProcessor;
        var syncByType = new Dictionary<string, int>(StringComparer.Ordinal);
        void CountSync(Il2CppSystem.Collections.Generic.List<EFT.SynchronizableObjects.SynchronizableObject> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (o == null) continue;
                string k = o.GetType().Name;
                syncByType.TryGetValue(k, out int prev);
                syncByType[k] = prev + 1;
            }
        }
        if (syncProc != null)
        {
            CountSync(syncProc._activeSynchronizableObjects);
            CountSync(syncProc._staticSynchronizableObjects);
        }

        object gameWorldDto = gw != null ? (object)new
        {
            location_id = gw.LocationId,
            registered_players = gw.RegisteredPlayers?.Count ?? 0,
            alive_players = gw.AllAlivePlayersList?.Count ?? 0,
            all_players_ever_existed = gw._allPlayersEverExistedByProfileId?.Count ?? 0,
            active_sync_objects = syncProc?._activeSynchronizableObjects?.Count ?? 0,
            static_sync_objects = syncProc?._staticSynchronizableObjects?.Count ?? 0,
            sync_objects_by_type = syncByType
        } : null;

        return new
        {
            in_raid = inRaid,
            in_hideout = inHideout,
            active_scene = SceneManager.GetActiveScene().name,
            loaded_scenes = loadedScenes,
            game_world = gameWorldDto,
            main_player = mainPlayerDto,
            notable_mods = (object)null
        };
    }

    private static object HarvestDebugLogs(CaptureHandle handle, ReplayDiagnosticPayload payload)
    {
        string logsDir = handle.LogsDir ?? Path.Combine(handle.Directory, "logs");
        Directory.CreateDirectory(logsDir);

        var copied = new List<object>();

        copied.Add(CopyLogFileSafe(payload.UnityPlayerLogPath, Path.Combine(logsDir, "Player.log"), "unity_player_log", MaxMainLogBytes));
        if (!string.IsNullOrWhiteSpace(payload.UnityPlayerPrevLogPath) && File.Exists(payload.UnityPlayerPrevLogPath))
        {
            copied.Add(CopyLogFileSafe(payload.UnityPlayerPrevLogPath, Path.Combine(logsDir, "Player-prev.log"), "unity_player_prev_log", MaxPrevLogBytes));
        }
        copied.Add(CopyLogFileSafe(payload.BepInExLogPath, Path.Combine(logsDir, "LogOutput.log"), "bepinex_log", MaxMainLogBytes));

        // SPT 5.0 native loader / fault logs (tushonka.log & tushonka.fault.*.log)
        HarvestTushonkaLogs(payload.GameRootPath, Path.GetDirectoryName(payload.BepInExLogPath), logsDir, copied);

        string latestEftDirName = null;
        var eftCopied = new List<object>();
        if (!string.IsNullOrWhiteSpace(payload.GameRootPath))
        {
            string eftLogsRoot = Path.Combine(payload.GameRootPath, "Logs");
            if (Directory.Exists(eftLogsRoot))
            {
                try
                {
                    var latestDir = new DirectoryInfo(eftLogsRoot)
                        .GetDirectories("log_*")
                        .OrderByDescending(d => d.LastWriteTimeUtc)
                        .FirstOrDefault();

                    if (latestDir != null)
                    {
                        latestEftDirName = latestDir.Name;
                        string destEftDir = Path.Combine(logsDir, "eft", latestDir.Name);
                        Directory.CreateDirectory(destEftDir);

                        long remainingBudget = MaxEftLogsTotalBytes;
                        var files = latestDir.GetFiles("*.log")
                            .OrderByDescending(f => f.LastWriteTimeUtc)
                            .Take(MaxEftLogFiles)
                            .ToArray();

                        for (int i = 0; i < files.Length && remainingBudget > 0; i++)
                        {
                            var f = files[i];
                            long cap = Math.Min(MaxMainLogBytes, remainingBudget);
                            var entry = CopyLogFileSafe(f.FullName, Path.Combine(destEftDir, f.Name), "eft_log", cap, out long writtenBytes);
                            eftCopied.Add(entry);
                            remainingBudget = Math.Max(0L, remainingBudget - writtenBytes);
                        }
                    }
                }
                catch (Exception ex)
                {
                    eftCopied.Add(new { kind = "eft_logs_dir", found = false, error = ex.Message });
                }
            }
        }

        // Also harvest latest sibling SPT server log tail (max 1 MB) when running locally alongside SPT server.
        object serverLogEntry = null;
        if (!string.IsNullOrWhiteSpace(payload.GameRootPath))
        {
            string[] serverLogDirs =
            {
                Path.Combine(payload.GameRootPath, "SPT_Runtime", "user", "logs", "spt"),
                Path.Combine(payload.GameRootPath, "SPT", "user", "logs", "spt"),
                Path.Combine(payload.GameRootPath, "user", "logs", "spt"),
                Path.Combine(payload.GameRootPath, "SPT_Runtime", "user", "logs"),
                Path.Combine(payload.GameRootPath, "SPT", "user", "logs"),
                Path.Combine(payload.GameRootPath, "user", "logs")
            };
            for (int i = 0; i < serverLogDirs.Length; i++)
            {
                if (!Directory.Exists(serverLogDirs[i])) continue;
                try
                {
                    var latestServerLog = new DirectoryInfo(serverLogDirs[i])
                        .GetFiles("spt*.log")
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (latestServerLog != null)
                    {
                        string destDir = Path.Combine(logsDir, "server");
                        Directory.CreateDirectory(destDir);
                        serverLogEntry = CopyLogFileSafe(
                            latestServerLog.FullName,
                            Path.Combine(destDir, latestServerLog.Name),
                            "spt_server_log",
                            1L * 1024L * 1024L);
                        break;
                    }
                }
                catch { }
            }
        }

        var logsManifest = new
        {
            copied_at_utc = DateTime.UtcNow.ToString("O"),
            core_logs = copied,
            eft_log_dir = latestEftDirName,
            eft_logs = eftCopied,
            server_log = serverLogEntry
        };

        try
        {
            WriteTextAtomic(Path.Combine(logsDir, "logs_manifest.json"), SerializeIndented(logsManifest));
        }
        catch { }

        return logsManifest;
    }

    internal static void HarvestTushonkaLogs(string gameRootPath, string bepInExRootPath, string logsDir, List<object> copied)
    {
        var searchDirs = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(bepInExRootPath) && Directory.Exists(bepInExRootPath)) searchDirs.Add(bepInExRootPath);
        if (!string.IsNullOrWhiteSpace(gameRootPath) && Directory.Exists(gameRootPath)) searchDirs.Add(gameRootPath);

        bool foundMain = false;
        for (int i = 0; i < searchDirs.Count && !foundMain; i++)
        {
            string candidate = Path.Combine(searchDirs[i], "tushonka.log");
            if (File.Exists(candidate))
            {
                copied?.Add(CopyLogFileSafe(candidate, Path.Combine(logsDir, "tushonka.log"), "tushonka_log", MaxMainLogBytes));
                foundMain = true;
            }
        }

        // Also harvest the most recent prior native fault report (tushonka.fault.*.log) if present.
        // Skip the running process's own tushonka.fault.<pid>.log, which the native loader keeps exclusively locked.
        try
        {
            string currentPidFault = $"tushonka.fault.{Environment.ProcessId}.log";
            FileInfo latestFault = null;
            for (int i = 0; i < searchDirs.Count; i++)
            {
                foreach (var f in new DirectoryInfo(searchDirs[i]).GetFiles("tushonka.fault.*.log"))
                {
                    if (string.Equals(f.Name, currentPidFault, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (latestFault == null || f.LastWriteTimeUtc > latestFault.LastWriteTimeUtc)
                        latestFault = f;
                }
            }
            if (latestFault != null)
            {
                copied?.Add(CopyLogFileSafe(latestFault.FullName, Path.Combine(logsDir, latestFault.Name), "tushonka_fault_log", MaxPrevLogBytes));
            }
        }
        catch { }
    }

    private static object CopyLogFileSafe(string srcPath, string destPath, string kind, long maxBytes)
        => CopyLogFileSafe(srcPath, destPath, kind, maxBytes, out _);

    internal static object CopyLogFileSafe(string srcPath, string destPath, string kind, long maxBytes, out long bytesWritten)
    {
        bytesWritten = 0;
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            return new { kind, found = false, source = srcPath };
        }

        string tmpPath = null;
        try
        {
            var fi = new FileInfo(srcPath);
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            tmpPath = destPath + ".tmp";

            bool truncated = false;
            long originalBytes;
            long headBytesWritten = 0;
            long tailBytesWritten = 0;
            long collapsedDuplicates = 0;

            using (var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                originalBytes = src.Length;

                if (maxBytes > 0 && originalBytes > maxBytes)
                {
                    truncated = true;
                    long headBudget = Math.Min(LogHeadPreserveBytes, maxBytes / 4);
                    long tailBudget = Math.Max(4096L, maxBytes - headBudget - 512L);

                    // 1. Preserve HEAD (startup header, plugin load list, first exception) with duplicate collapse
                    byte[] headBuf = ReadExactSegment(src, 0, (int)Math.Min(headBudget, originalBytes));
                    string headText = CollapseConsecutiveDuplicateLines(
                        TrimToLastNewline(Encoding.UTF8.GetString(headBuf)),
                        out long headCollapsed);
                    collapsedDuplicates += headCollapsed;
                    byte[] headOut = Utf8NoBom.GetBytes(headText);
                    dst.Write(headOut, 0, headOut.Length);
                    headBytesWritten = headOut.Length;
                    bytesWritten += headOut.Length;

                    long omittedBytes = Math.Max(0L, originalBytes - headBudget - tailBudget);
                    byte[] banner = Utf8NoBom.GetBytes(
                        $"\n[ODT-Telemetry: preserved head ({headOut.Length} B) + tail (~{tailBudget} B) of {originalBytes} total bytes; omitted ~{omittedBytes} middle bytes]\n");
                    dst.Write(banner, 0, banner.Length);
                    bytesWritten += banner.Length;

                    // 2. Preserve TAIL aligned cleanly to a line boundary, also collapsing spam loops
                    long tailStart = Math.Max(headBudget, originalBytes - tailBudget);
                    int tailLen = (int)Math.Min(tailBudget, originalBytes - tailStart);
                    byte[] tailBuf = ReadExactSegment(src, tailStart, tailLen);
                    string tailRaw = TrimLeadingPartialLine(Encoding.UTF8.GetString(tailBuf));
                    string tailText = CollapseConsecutiveDuplicateLines(tailRaw, out long tailCollapsed);
                    collapsedDuplicates += tailCollapsed;
                    byte[] tailOut = Utf8NoBom.GetBytes(tailText);
                    dst.Write(tailOut, 0, tailOut.Length);
                    tailBytesWritten = tailOut.Length;
                    bytesWritten += tailOut.Length;
                }
                else
                {
                    // File fits inside budget: still collapse repetitive spam storms (>= 5 identical consecutive lines)
                    byte[] fullBuf = ReadExactSegment(src, 0, (int)Math.Min(originalBytes, Math.Max(maxBytes, 64L * 1024L * 1024L)));
                    string fullText = CollapseConsecutiveDuplicateLines(Encoding.UTF8.GetString(fullBuf), out collapsedDuplicates);
                    byte[] outBytes = Utf8NoBom.GetBytes(fullText);
                    dst.Write(outBytes, 0, outBytes.Length);
                    bytesWritten = outBytes.Length;
                }
            }

            RingRecorder.ReplaceFileAtomic(tmpPath, destPath);
            return new
            {
                kind,
                found = true,
                file = Path.GetFileName(destPath),
                source = srcPath,
                original_bytes = originalBytes,
                copied_bytes = bytesWritten,
                truncated,
                head_bytes = headBytesWritten,
                tail_bytes = tailBytesWritten,
                collapsed_duplicate_lines = collapsedDuplicates,
                mtime_utc = fi.LastWriteTimeUtc.ToString("O")
            };
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(tmpPath))
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
            return new
            {
                kind,
                found = true,
                source = srcPath,
                error = ex.Message
            };
        }
    }

    private static byte[] ReadExactSegment(FileStream src, long offset, int length)
    {
        if (length <= 0) return Array.Empty<byte>();
        src.Seek(offset, SeekOrigin.Begin);
        byte[] buf = new byte[length];
        int totalRead = 0;
        while (totalRead < length)
        {
            int n = src.Read(buf, totalRead, length - totalRead);
            if (n <= 0) break;
            totalRead += n;
        }
        if (totalRead == length) return buf;
        byte[] trimmed = new byte[totalRead];
        Buffer.BlockCopy(buf, 0, trimmed, 0, totalRead);
        return trimmed;
    }

    private static string TrimToLastNewline(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int idx = text.LastIndexOf('\n');
        return idx >= 0 ? text.Substring(0, idx + 1) : text;
    }

    private static string TrimLeadingPartialLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int idx = text.IndexOf('\n');
        return idx >= 0 && idx + 1 < text.Length ? text.Substring(idx + 1) : text;
    }

    internal static string CollapseConsecutiveDuplicateLines(string text, out long collapsedCount)
    {
        collapsedCount = 0;
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        long collapsed = 0;
        var sb = new StringBuilder(Math.Min(text.Length, 1024 * 1024));
        using var reader = new StringReader(text);
        string prev = null;
        int repeat = 0;
        string line;

        void FlushRepeat()
        {
            if (repeat <= 0) return;
            if (repeat < 4)
            {
                for (int i = 0; i < repeat; i++)
                {
                    sb.Append(prev).Append('\n');
                }
            }
            else
            {
                collapsed += repeat;
                sb.Append("[ODT-Telemetry: previous line repeated ").Append(repeat).Append("x]\n");
            }
            repeat = 0;
        }

        while ((line = reader.ReadLine()) != null)
        {
            if (prev != null && string.Equals(line, prev, StringComparison.Ordinal))
            {
                repeat++;
                continue;
            }

            FlushRepeat();
            sb.Append(line).Append('\n');
            prev = line;
        }

        FlushRepeat();
        collapsedCount = collapsed;
        return sb.ToString();
    }

    private static object ScanSiblingServerMods(string gameRootPath)
    {
        if (string.IsNullOrWhiteSpace(gameRootPath)) return new { found = false, mods = Array.Empty<object>() };

        string[] candidates =
        {
            Path.Combine(gameRootPath, "SPT_Runtime", "user", "mods"),
            Path.Combine(gameRootPath, "SPT", "user", "mods"),
            Path.Combine(gameRootPath, "user", "mods")
        };

        string modsDir = null;
        for (int i = 0; i < candidates.Length; i++)
        {
            if (Directory.Exists(candidates[i]))
            {
                modsDir = candidates[i];
                break;
            }
        }

        if (modsDir == null)
        {
            return new { found = false, mods = Array.Empty<object>() };
        }

        var list = new List<object>();
        try
        {
            var dirs = Directory.GetDirectories(modsDir);
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < dirs.Length && i < 256; i++)
            {
                string d = dirs[i];
                string folder = Path.GetFileName(d);
                string version = null;
                string author = null;

                string pkgPath = Path.Combine(d, "package.json");
                if (File.Exists(pkgPath))
                {
                    try
                    {
                        var pkg = TelemetryJson.ParseObject(File.ReadAllText(pkgPath, Encoding.UTF8));
                        version = pkg.GetString("version");
                        author = pkg.GetString("author");
                    }
                    catch { }
                }

                if (string.IsNullOrEmpty(version))
                {
                    try
                    {
                        var dlls = Directory.GetFiles(d, "*.dll", SearchOption.TopDirectoryOnly);
                        if (dlls.Length > 0)
                        {
                            var fvi = FileVersionInfo.GetVersionInfo(dlls[0]);
                            version = !string.IsNullOrEmpty(fvi.ProductVersion) ? fvi.ProductVersion : fvi.FileVersion;
                        }
                    }
                    catch { }
                }

                list.Add(new { name = folder, version, author });
            }
        }
        catch (Exception ex)
        {
            return new { found = true, path = modsDir, error = ex.Message, count = list.Count, mods = list };
        }

        return new
        {
            found = true,
            path = modsDir,
            count = list.Count,
            mods = list
        };
    }

    private static object ComputeFrameStats(FrameSample[] frames)
    {
        if (frames == null || frames.Length == 0)
        {
            return new { count = 0 };
        }

        int n = frames.Length;
        var dts = new float[n];
        double sum = 0.0;
        float maxDt = 0f;
        int gcFrames = 0;
        int gcGen0Total = 0;

        for (int i = 0; i < n; i++)
        {
            float dt = frames[i].DtMs;
            dts[i] = dt;
            sum += dt;
            if (dt > maxDt) maxDt = dt;
            if (frames[i].GcGen0Delta > 0)
            {
                gcFrames++;
                gcGen0Total += frames[i].GcGen0Delta;
            }
        }

        Array.Sort(dts);
        double mean = sum / n;
        double p50 = dts[n / 2];
        double p95 = dts[Math.Min(n - 1, (int)(n * 0.95))];
        double p99 = dts[Math.Min(n - 1, (int)(n * 0.99))];

        return new
        {
            count = n,
            duration_sec = Math.Round(Math.Max(0.0, frames[n - 1].TimeSec - frames[0].TimeSec), 2),
            mean_dt_ms = Math.Round(mean, 3),
            p50_dt_ms = Math.Round(p50, 3),
            p95_dt_ms = Math.Round(p95, 3),
            p99_dt_ms = Math.Round(p99, 3),
            max_dt_ms = Math.Round(maxDt, 3),
            fps_p50 = p50 > 0.001 ? Math.Round(1000.0 / p50, 1) : 0.0,
            gc_gen0_frames = gcFrames,
            gc_gen0_total = gcGen0Total
        };
    }

    private static object BuildTriageSummary(Dictionary<string, string> serializedByKey, string statusJsonText)
    {
        long? totalErrors = null;
        int? distinctErrorKeys = null;
        int? gcModeFlips = null;
        int? playerLoopReplacements = null;
        int? botsAlive = null;
        int? botsStuckDead = null;
        int? deadWithoutCorpse = null;
        int? harmonyCollisions = null;
        int? harmonyGshared = null;
        int? harmonyAsyncTranspilers = null;
        int? mipAnomalies = null;
        int? cullingAnomalies = null;
        int? memoryAnomalies = null;
        bool vramOversubscribed = false;
        int? loadedMods = null;
        long? hangsCount = null;
        long? hitchesSampled = null;
        long? lowFpsBursts = null;
        bool ramCommitExceedsPhysical = false;
        bool workingSetTrimmed = false;
        bool isHeadless = false;

        if (!string.IsNullOrEmpty(statusJsonText))
        {
            try
            {
                var stRoot = TelemetryJson.ParseObject(statusJsonText);
                var sys = stRoot.GetObject("system");
                var mem = sys.GetObject("memory");
                isHeadless = sys.GetBool("is_headless") ?? false;
                double sysRamMb = sys.GetDouble("system_ram_mb") ?? 0.0;
                double privMb = mem.GetDouble("process_private_mb") ?? 0.0;
                double wsMb = mem.GetDouble("process_working_set_mb") ?? 0.0;
                double commitChargeMb = mem.GetDouble("commit_charge_mb") ?? 0.0;
                double sysAvailMb = mem.GetDouble("system_ram_avail_mb") ?? -1.0;
                double memLoadPct = mem.GetDouble("system_memory_load_pct") ?? -1.0;

                bool hasPhysPressure = (sysAvailMb >= 0.0 && sysAvailMb < 6144.0)
                    || (memLoadPct >= 0.0 && memLoadPct >= 88.0);
                bool hasPhysTelemetry = sysAvailMb >= 0.0 || memLoadPct >= 0.0;

                if (sysRamMb > 0.0 && (privMb > sysRamMb * 0.85 || (commitChargeMb > sysRamMb * 0.95 && (!hasPhysTelemetry || hasPhysPressure))))
                {
                    ramCommitExceedsPhysical = true;
                }

                bool trimPressure = hasPhysTelemetry
                    ? ((sysAvailMb >= 0.0 && sysAvailMb < 6144.0) || memLoadPct >= 80.0 || (sysRamMb > 0.0 && privMb > sysRamMb * 0.70))
                    : (sysRamMb <= 0.0 || privMb > sysRamMb * 0.70);
                if (privMb > 4096.0 && wsMb > 0.0 && wsMb < privMb * 0.65 && trimPressure)
                {
                    workingSetTrimmed = true;
                }
            }
            catch { }
        }

        if (TryParseObj(serializedByKey, "errors", out var errObj))
        {
            totalErrors = errObj.GetLong("total_errors");
            distinctErrorKeys = errObj.GetInt("distinct_error_keys");
            gcModeFlips = errObj.GetInt("gc_mode_flip_count");
            playerLoopReplacements = errObj.GetInt("player_loop_replacement_count");
        }

        if (TryParseObj(serializedByKey, "hangs", out var hangsObj))
        {
            hangsCount = hangsObj.GetLong("total_freezes");
            hitchesSampled = hangsObj.GetLong("total_hitches");
            lowFpsBursts = hangsObj.GetLong("total_bursts");
        }

        if (TryParseObj(serializedByKey, "culling", out var cullObj))
        {
            cullingAnomalies = cullObj.GetInt("anomaly_count");
        }

        if (TryParseObj(serializedByKey, "memory", out var memSnapObj))
        {
            memoryAnomalies = memSnapObj.GetInt("anomaly_count");
        }

        if (TryParseObj(serializedByKey, "bots", out var botsObj))
        {
            var counts = botsObj.GetObject("counts");
            botsAlive = counts.GetInt("alive");
            botsStuckDead = counts.GetInt("stuck_dead");
            deadWithoutCorpse = counts.GetInt("dead_without_corpse");
        }

        if (TryParseObj(serializedByKey, "harmony", out var harmObj))
        {
            harmonyCollisions = harmObj.GetInt("total_collisions");
            harmonyGshared = harmObj.GetInt("gshared_hazards_count");
            harmonyAsyncTranspilers = harmObj.GetInt("async_transpiler_hazards_count");
        }

        if (TryParseObj(serializedByKey, "mipstreaming", out var mipObj))
        {
            mipAnomalies = mipObj.GetInt("anomaly_count");
            var anomArr = mipObj.GetArray("anomalies");
            if (anomArr != null)
            {
                for (int i = 0; i < anomArr.Count; i++)
                {
                    string a = anomArr[i].AsString() ?? string.Empty;
                    if (a.StartsWith("VRAM_OVERSUBSCRIBED", StringComparison.Ordinal))
                    {
                        vramOversubscribed = true;
                        break;
                    }
                }
            }
        }

        if (TryParseObj(serializedByKey, "mods", out var modsObj))
        {
            loadedMods = modsObj.GetInt("count");
        }

        return new
        {
            is_headless = isHeadless,
            loaded_mods = loadedMods,
            total_errors = totalErrors,
            distinct_error_keys = distinctErrorKeys,
            gc_mode_flips = gcModeFlips,
            player_loop_replacements = playerLoopReplacements,
            bots_alive = botsAlive,
            bots_stuck_dead = botsStuckDead,
            dead_without_corpse = deadWithoutCorpse,
            harmony_collisions = harmonyCollisions,
            harmony_gshared_hazards = harmonyGshared,
            harmony_async_transpiler_hazards = harmonyAsyncTranspilers,
            mipstreaming_anomalies = mipAnomalies,
            culling_anomalies = cullingAnomalies,
            memory_anomalies = memoryAnomalies,
            vram_oversubscribed = vramOversubscribed,
            ram_commit_exceeds_physical = ramCommitExceedsPhysical,
            working_set_trimmed = workingSetTrimmed,
            hangs_count = hangsCount,
            hitches_sampled = hitchesSampled,
            low_fps_bursts = lowFpsBursts
        };
    }

    private static bool TryParseObj(Dictionary<string, string> map, string key, out JsonObject obj)
    {
        obj = null;
        if (!map.TryGetValue(key, out string raw) || string.IsNullOrEmpty(raw)) return false;
        return TelemetryJson.TryParseObject(raw, out obj);
    }

    private static string SerializeIndented(object obj)
    {
        return TelemetryJson.SerializeIndented(obj);
    }

    private static void WriteTextAtomic(string destPath, string content)
    {
        string dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmpPath = destPath + ".tmp";
        try
        {
            File.WriteAllText(tmpPath, content ?? string.Empty, Utf8NoBom);
            RingRecorder.ReplaceFileAtomic(tmpPath, destPath);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
