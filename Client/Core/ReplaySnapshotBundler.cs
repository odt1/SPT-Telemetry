using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using Comfort.Common;
using EFT;
using EFT.HealthSystem;
using EFT.Settings;
using EFT.Settings.Graphics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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

internal sealed class ReplayDiagnosticPayload
{
    public bool IncludeDiagnostics { get; set; }
    public bool IncludeLogs { get; set; }
    public bool ArchiveZip { get; set; }
    public double CaptureMainThreadMs { get; set; }
    public string CapturedAtUtc { get; set; }
    public object Status { get; set; }
    public object SystemInfo { get; set; }
    public List<CapturedSnapshotItem> Snapshots { get; } = new();

    // Resolved on main thread so background I/O never touches Unity APIs.
    public string UnityPlayerLogPath { get; set; }
    public string UnityPlayerPrevLogPath { get; set; }
    public string BepInExLogPath { get; set; }
    public string GameRootPath { get; set; }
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
    private const int MaxEftLogFiles = 20;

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

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerSettings SafeJsonSettings = new()
    {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    };

    private static readonly (string SnapshotName, string FileName, Dictionary<string, string> Query)[] DomainSnapshots =
    {
        ("errors", "errors.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("bots", "bots.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("mods", "mods.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("configs", "configs_changed.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["changed_only"] = "true" }),
        ("harmony", "harmony.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("leaks", "leaks.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("mipstreaming", "mipstreaming.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("shadows", "shadows.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("scene", "scene.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        ("ui", "ui.json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
    };

    internal static ReplayDiagnosticPayload CaptureOnMainThread(
        TelemetryRegistry registry,
        Func<object> statusProvider,
        CaptureHandle handle,
        bool includeDiagnostics,
        bool includeLogs,
        bool archiveZip = false)
    {
        var totalSw = Stopwatch.StartNew();
        var payload = new ReplayDiagnosticPayload
        {
            IncludeDiagnostics = includeDiagnostics,
            IncludeLogs = includeLogs,
            ArchiveZip = archiveZip,
            CapturedAtUtc = DateTime.UtcNow.ToString("O")
        };

        handle.DiagnosticsIncluded = includeDiagnostics;
        handle.LogsIncluded = includeLogs;
        handle.ArchiveIncluded = archiveZip;
        handle.ArchivePath = archiveZip ? ResolveArchiveZipPath(handle) : null;
        handle.ArchiveBytes = 0;
        handle.ManifestPath = Path.Combine(handle.Directory, "replay_manifest.json");
        handle.SnapshotsDir = includeDiagnostics ? Path.Combine(handle.Directory, "snapshots") : null;
        handle.LogsDir = includeLogs ? Path.Combine(handle.Directory, "logs") : null;

        if (includeLogs)
        {
            ResolveLogPathsOnMainThread(payload);
        }

        if (includeDiagnostics)
        {
            try { payload.Status = statusProvider?.Invoke(); }
            catch (Exception ex) { payload.Status = new { error = ex.Message }; }

            try { payload.SystemInfo = BuildSystemInfo(); }
            catch (Exception ex) { payload.SystemInfo = new { error = ex.Message }; }

            CaptureCustomSnapshot(payload, "player_state", "player_state.json", BuildPlayerStateSnapshot);

            if (registry != null)
            {
                for (int i = 0; i < DomainSnapshots.Length; i++)
                {
                    var spec = DomainSnapshots[i];
                    if (!registry.TryGetSnapshot(spec.SnapshotName, out var handler)) continue;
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

        var snapshotManifest = new List<object>();
        var serializedByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (payload != null && payload.IncludeDiagnostics)
        {
            try
            {
                string statusJson = SerializeIndented(new
                {
                    captured_at_utc = payload.CapturedAtUtc,
                    status = payload.Status,
                    system = payload.SystemInfo
                });
                WriteTextAtomic(Path.Combine(handle.Directory, "status.json"), statusJson);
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

        try
        {
            bool archiveRequested = payload?.ArchiveZip ?? false;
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
                frame_stats = ComputeFrameStats(frames),
                triage = BuildTriageSummary(serializedByKey),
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

        if (payload != null && payload.ArchiveZip)
        {
            CreateReplayZipArchive(handle);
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

    internal static void CreateReplayZipArchive(CaptureHandle handle)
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
                    using var srcStream = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    srcStream.CopyTo(entryStream);
                }
            }

            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }
            File.Move(tmpPath, zipPath);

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
        return Task.Run(() =>
        {
            try
            {
                WriteAllSync(handle, frames, payload);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] Failed writing replay bundle ({handle?.Directory}): {ex.Message}");
            }
        });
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

    private static object BuildSystemInfo()
    {
        long workingSet = 0;
        long privateMem = 0;
        int pid = 0;
        try
        {
            using var proc = Process.GetCurrentProcess();
            pid = proc.Id;
            workingSet = proc.WorkingSet64;
            privateMem = proc.PrivateMemorySize64;
        }
        catch { }

        // Unity's Mono Process.WorkingSet64 / PrivateMemorySize64 return 0; query Win32 directly.
        if (workingSet <= 0 || privateMem <= 0)
        {
            try
            {
                var pmc = new ProcessMemoryCountersEx
                {
                    cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>()
                };
                if (K32GetProcessMemoryInfo(GetCurrentProcess(), out pmc, pmc.cb))
                {
                    if (workingSet <= 0) workingSet = (long)pmc.WorkingSetSize.ToUInt64();
                    if (privateMem <= 0) privateMem = (long)pmc.PrivateUsage.ToUInt64();
                }
            }
            catch { }
        }

        const double mb = 1024.0 * 1024.0;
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
                    eftGraphics = new
                    {
                        graphics_quality = g.GraphicsQuality?.Value,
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
                        mip_streaming = g.MipStreaming?.Value,
                        mip_streaming_buffer_size = g.MipStreamingBufferSize?.Value,
                        mip_streaming_io_count = g.MipStreamingIOCount?.Value,
                        ssao = g.Ssao?.Value.ToString(),
                        ssr = g.SSR?.Value.ToString(),
                        anti_aliasing = g.AntiAliasing?.Value.ToString(),
                        nvidia_reflex = g.NVidiaReflex?.Value.ToString(),
                        high_quality_fog = g.HighQualityFog?.Value,
                        grass_shadow = g.GrassShadow?.Value,
                        high_quality_color = g.HighQualityColor?.Value,
                        volumetric_light = g.VolumetricLight?.Value,
                        dlss_mode = g.DLSSMode?.Value.ToString(),
                        dlss_preset = g.DLSSPreset?.Value.ToString(),
                        fsr2_mode = g.FSR2Mode?.Value.ToString(),
                        fsr3_mode = g.FSR3Mode?.Value.ToString()
                    };
                }
            }
        }
        catch { }

        return new
        {
            pid,
            uptime_sec = Math.Round(Time.realtimeSinceStartup, 2),
            frame = Time.frameCount,
            app_version = Application.version,
            unity_version = Application.unityVersion,
            os = SystemInfo.operatingSystem,
            cpu = SystemInfo.processorType,
            cpu_cores = SystemInfo.processorCount,
            system_ram_mb = SystemInfo.systemMemorySize,
            gpu = SystemInfo.graphicsDeviceName,
            gpu_vram_mb = SystemInfo.graphicsMemorySize,
            gpu_api = SystemInfo.graphicsDeviceType.ToString(),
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
            memory = new
            {
                process_working_set_mb = Math.Round(workingSet / mb, 2),
                process_private_mb = Math.Round(privateMem / mb, 2),
                unity_total_allocated_mb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / mb, 2),
                unity_total_reserved_mb = Math.Round(Profiler.GetTotalReservedMemoryLong() / mb, 2),
                mono_used_mb = Math.Round(Profiler.GetMonoUsedSizeLong() / mb, 2),
                mono_heap_mb = Math.Round(Profiler.GetMonoHeapSizeLong() / mb, 2),
                gc_total_mb = Math.Round(GC.GetTotalMemory(false) / mb, 2),
                gc_mode = GarbageCollector.GCMode.ToString(),
                gc_incremental = GarbageCollector.isIncremental,
                gc_gen0_count = GC.CollectionCount(0),
                gc_gen1_count = GC.CollectionCount(1),
                gc_gen2_count = GC.CollectionCount(2)
            }
        };
    }

    private static object BuildPlayerStateSnapshot()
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
        bool inHideout = gw is HideoutGameWorld;
        Player mp = gw != null ? gw.MainPlayer : null;
        bool inRaid = gw != null && !inHideout && mp != null;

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

        object gameWorldDto = gw != null ? (object)new
        {
            location_id = gw.LocationId,
            registered_players = gw.RegisteredPlayers?.Count ?? 0,
            alive_players = gw.AllAlivePlayersList?.Count ?? 0,
            all_players_ever_existed = gw._allPlayersEverExisted?.Count ?? 0,
            active_sync_objects = gw.SynchronizableObjectLogicProcessor?._activeSynchronizableObjects?.Count ?? 0
        } : null;

        return new
        {
            in_raid = inRaid,
            in_hideout = inHideout,
            active_scene = SceneManager.GetActiveScene().name,
            loaded_scenes = loadedScenes,
            game_world = gameWorldDto,
            main_player = mainPlayerDto,
            notable_mods = ReflectionBridge.GetGraphicsModStates()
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

        var logsManifest = new
        {
            copied_at_utc = DateTime.UtcNow.ToString("O"),
            core_logs = copied,
            eft_log_dir = latestEftDirName,
            eft_logs = eftCopied
        };

        try
        {
            WriteTextAtomic(Path.Combine(logsDir, "logs_manifest.json"), SerializeIndented(logsManifest));
        }
        catch { }

        return logsManifest;
    }

    private static object CopyLogFileSafe(string srcPath, string destPath, string kind, long maxBytes)
        => CopyLogFileSafe(srcPath, destPath, kind, maxBytes, out _);

    private static object CopyLogFileSafe(string srcPath, string destPath, string kind, long maxBytes, out long bytesWritten)
    {
        bytesWritten = 0;
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            return new { kind, found = false, source = srcPath };
        }

        try
        {
            var fi = new FileInfo(srcPath);
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            string tmpPath = destPath + ".tmp";

            bool truncated = false;
            long originalBytes;

            using (var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                originalBytes = src.Length;
                if (originalBytes > maxBytes && maxBytes > 0)
                {
                    truncated = true;
                    long startOffset = originalBytes - maxBytes;
                    src.Seek(startOffset, SeekOrigin.Begin);

                    // Advance past partial first line so UTF-8 characters and log lines stay intact.
                    int b;
                    int skipped = 0;
                    while (skipped < 4096 && (b = src.ReadByte()) >= 0)
                    {
                        skipped++;
                        if (b == '\n') break;
                    }

                    byte[] banner = Utf8NoBom.GetBytes(
                        $"[ODT-Telemetry: truncated to trailing ~{maxBytes} bytes of {originalBytes} total bytes]\n");
                    dst.Write(banner, 0, banner.Length);
                    bytesWritten += banner.Length;
                }

                byte[] buf = new byte[65536];
                long remaining = maxBytes > 0 ? maxBytes : long.MaxValue;
                int read;
                while (remaining > 0 && (read = src.Read(buf, 0, (int)Math.Min(buf.Length, remaining))) > 0)
                {
                    dst.Write(buf, 0, read);
                    bytesWritten += read;
                    remaining -= read;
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
                mtime_utc = fi.LastWriteTimeUtc.ToString("O")
            };
        }
        catch (Exception ex)
        {
            return new
            {
                kind,
                found = true,
                source = srcPath,
                error = ex.Message
            };
        }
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

    private static object BuildTriageSummary(Dictionary<string, string> serializedByKey)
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
        int? mipAnomalies = null;
        int? loadedMods = null;

        if (TryParseObj(serializedByKey, "errors", out var errObj))
        {
            totalErrors = errObj.Value<long?>("total_errors");
            distinctErrorKeys = errObj.Value<int?>("distinct_error_keys");
            gcModeFlips = errObj.Value<int?>("gc_mode_flip_count");
            playerLoopReplacements = errObj.Value<int?>("player_loop_replacement_count");
        }

        if (TryParseObj(serializedByKey, "bots", out var botsObj))
        {
            var counts = botsObj["counts"] as JObject;
            botsAlive = counts?.Value<int?>("alive");
            botsStuckDead = counts?.Value<int?>("stuck_dead");
            deadWithoutCorpse = counts?.Value<int?>("dead_without_corpse");
        }

        if (TryParseObj(serializedByKey, "harmony", out var harmObj))
        {
            harmonyCollisions = harmObj.Value<int?>("total_collisions");
            harmonyGshared = harmObj.Value<int?>("gshared_hazards_count");
        }

        if (TryParseObj(serializedByKey, "mipstreaming", out var mipObj))
        {
            mipAnomalies = mipObj.Value<int?>("anomaly_count");
        }

        if (TryParseObj(serializedByKey, "mods", out var modsObj))
        {
            loadedMods = modsObj.Value<int?>("count");
        }

        return new
        {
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
            mipstreaming_anomalies = mipAnomalies
        };
    }

    private static bool TryParseObj(Dictionary<string, string> map, string key, out JObject obj)
    {
        obj = null;
        if (!map.TryGetValue(key, out string raw) || string.IsNullOrEmpty(raw)) return false;
        try
        {
            obj = JObject.Parse(raw);
            return obj != null;
        }
        catch
        {
            return false;
        }
    }

    private static string SerializeIndented(object obj)
    {
        return JsonConvert.SerializeObject(obj, Formatting.Indented, SafeJsonSettings);
    }

    private static void WriteTextAtomic(string destPath, string content)
    {
        string dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmpPath = destPath + ".tmp";
        File.WriteAllText(tmpPath, content ?? string.Empty, Utf8NoBom);
        RingRecorder.ReplaceFileAtomic(tmpPath, destPath);
    }
}
