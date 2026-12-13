using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Core;

internal sealed class SessionRaidEntry
{
    public int RaidIndex { get; set; }
    public string Map { get; set; }
    public string StartedAtUtc { get; set; }
    public string EndedAtUtc { get; set; }
    public float StartRealtime { get; set; }
    public double DurationSec { get; set; }
    public double? LoadSec { get; set; }
    public double? ExfilUnloadSec { get; set; }

    public double StartMonoHeapMb { get; set; }
    public double EndMonoHeapMb { get; set; }
    public double StartPrivateMb { get; set; }
    public double EndPrivateMb { get; set; }
    public double StartWorkingSetMb { get; set; }
    public double EndWorkingSetMb { get; set; }
    public double StartNonStreamingMb { get; set; }
    public double EndNonStreamingMb { get; set; }
    public double? StartRtMb { get; set; }
    public double? EndRtMb { get; set; }
    public int StartTex2dCount { get; set; }
    public int EndTex2dCount { get; set; }
    public int HarmonyPatchedCount { get; set; }
    public int StartBundleCount { get; set; }
    public int EndBundleCount { get; set; }
    public int? StartPoolsCount { get; set; }
    public int? EndPoolsCount { get; set; }
    public int? StartDontDestroyPoolsCount { get; set; }
    public int? EndDontDestroyPoolsCount { get; set; }
    public double? StartDxgiLocalMb { get; set; }
    public double? EndDxgiLocalMb { get; set; }
    public double? StartDxgiNonlocalMb { get; set; }
    public double? EndDxgiNonlocalMb { get; set; }
    public ulong StartMipUploadCount { get; set; }
    public ulong EndMipUploadCount { get; set; }

    internal object ToDto() => new
    {
        raid_index = RaidIndex,
        map = Map,
        started_at_utc = StartedAtUtc,
        ended_at_utc = EndedAtUtc,
        duration_sec = Math.Round(DurationSec, 1),
        load_sec = LoadSec.HasValue ? Math.Round(LoadSec.Value, 2) : (double?)null,
        exfil_unload_sec = ExfilUnloadSec.HasValue ? Math.Round(ExfilUnloadSec.Value, 2) : (double?)null,
        start_mono_heap_mb = Math.Round(StartMonoHeapMb, 2),
        end_mono_heap_mb = Math.Round(EndMonoHeapMb, 2),
        start_private_mb = Math.Round(StartPrivateMb, 2),
        end_private_mb = Math.Round(EndPrivateMb, 2),
        start_working_set_mb = Math.Round(StartWorkingSetMb, 2),
        end_working_set_mb = Math.Round(EndWorkingSetMb, 2),
        start_non_streaming_mb = Math.Round(StartNonStreamingMb, 2),
        end_non_streaming_mb = Math.Round(EndNonStreamingMb, 2),
        start_rt_mb = StartRtMb.HasValue ? Math.Round(StartRtMb.Value, 2) : (double?)null,
        end_rt_mb = EndRtMb.HasValue ? Math.Round(EndRtMb.Value, 2) : (double?)null,
        start_tex2d_count = StartTex2dCount,
        end_tex2d_count = EndTex2dCount,
        harmony_patched_count = HarmonyPatchedCount,
        start_bundle_count = StartBundleCount,
        end_bundle_count = EndBundleCount,
        start_pools_count = StartPoolsCount,
        end_pools_count = EndPoolsCount,
        start_dont_destroy_pools_count = StartDontDestroyPoolsCount,
        end_dont_destroy_pools_count = EndDontDestroyPoolsCount,
        start_dxgi_local_mb = StartDxgiLocalMb.HasValue ? Math.Round(StartDxgiLocalMb.Value, 1) : (double?)null,
        end_dxgi_local_mb = EndDxgiLocalMb.HasValue ? Math.Round(EndDxgiLocalMb.Value, 1) : (double?)null,
        start_dxgi_nonlocal_mb = StartDxgiNonlocalMb.HasValue ? Math.Round(StartDxgiNonlocalMb.Value, 1) : (double?)null,
        end_dxgi_nonlocal_mb = EndDxgiNonlocalMb.HasValue ? Math.Round(EndDxgiNonlocalMb.Value, 1) : (double?)null,
        start_mip_upload_count = StartMipUploadCount,
        end_mip_upload_count = EndMipUploadCount,
        mip_uploads_delta = EndMipUploadCount >= StartMipUploadCount ? EndMipUploadCount - StartMipUploadCount : 0UL
    };
}

// Tracks cross-raid progression across a single game session (load time, exfil unload time,
// RAM/VRAM/Mono/RT/Tex2D/Harmony growth) so a single F10 capture on Raid 3 immediately shows
// multi-raid accumulation even when earlier raids had no F10 captures.
internal sealed class SessionRaidLedger
{
    private const int MaxStoredRaids = 32;
    private const double BytesPerMb = 1048576.0;

    private readonly object _sync = new();
    private readonly string _sessionStartUtc = DateTime.UtcNow.ToString("O");
    private readonly List<SessionRaidEntry> _completedRaids = new();
    private SessionRaidEntry _currentRaid;
    private int _nextRaidIndex = 1;
    private bool _wasInRaid;
    private bool _inRaidLoadPhase;
    private float _loadSignalAt = -1f;
    private float _exfilEndedAt = -1f;
    private SessionRaidEntry _pendingExfilEntry;
    private bool _sceneHooked;

    internal static bool IsRaidLoadingScreen(string screenType)
    {
        if (string.IsNullOrEmpty(screenType)) return false;
        return string.Equals(screenType, "TimeHasCome", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "FinalCountdown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Reconnect", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsIdleMenuOrHideoutScreen(string screenType)
    {
        if (string.IsNullOrEmpty(screenType)) return false;
        return string.Equals(screenType, "MainMenu", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Inventory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Traders", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Trader", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "FleaMarket", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Hideout", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "HideoutAreaItemsTransfer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "HideoutAreaMannequinEquipment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "HideoutCircleOfCultists", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "SelectRaidSide", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "SelectLocation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "KeyAccess", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "MapPoints", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "MatchMakerAccept", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Insurance", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "OfflineRaid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Handbook", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "WeaponModding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "EditBuild", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "EquipmentBuilds", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "Settings", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "ProfileLoading", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "ExitStatus", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "KillList", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "SessionStatistics", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "SessionExperience", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "HealthTreatment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "ScavInventory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screenType, "TransferItems", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsNonRaidBackgroundScene(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName)) return true;
        return sceneName.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("CommonUI", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("EnvironmentUI", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("Preloader", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("EmptyScene", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("bunker_2", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("Hideout", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal void Initialize()
    {
        if (!_sceneHooked)
        {
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            _sceneHooked = true;
        }
    }

    internal void Shutdown()
    {
        if (_sceneHooked)
        {
            try { SceneManager.sceneLoaded -= OnSceneLoaded; } catch { }
            try { SceneManager.sceneUnloaded -= OnSceneUnloaded; } catch { }
            _sceneHooked = false;
        }
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (string.IsNullOrEmpty(scene.name)) return;
        string name = scene.name;

        bool isMenu = name.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("CommonUI", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("EnvironmentUI", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Preloader", StringComparison.OrdinalIgnoreCase) >= 0;

        if (isMenu)
        {
            _loadSignalAt = -1f;
            _inRaidLoadPhase = false;
        }
        else if (!IsNonRaidBackgroundScene(name) && !_wasInRaid && _inRaidLoadPhase && _loadSignalAt < 0f)
        {
            _loadSignalAt = Time.realtimeSinceStartup;
        }

        if (isMenu && _pendingExfilEntry != null && _exfilEndedAt >= 0f)
        {
            double unloadSec = Math.Max(0.0, Time.realtimeSinceStartup - _exfilEndedAt);
            lock (_sync)
            {
                _pendingExfilEntry.ExfilUnloadSec = unloadSec;
                _pendingExfilEntry = null;
                _exfilEndedAt = -1f;
            }
        }
    }

    private void OnSceneUnloaded(Scene scene)
    {
        if (_pendingExfilEntry != null && _exfilEndedAt >= 0f)
        {
            string name = scene.name ?? string.Empty;
            if (!string.IsNullOrEmpty(name) &&
                name.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) < 0 &&
                name.IndexOf("UI", StringComparison.OrdinalIgnoreCase) < 0)
            {
                double unloadSec = Math.Max(0.0, Time.realtimeSinceStartup - _exfilEndedAt);
                lock (_sync)
                {
                    if (_pendingExfilEntry != null && !_pendingExfilEntry.ExfilUnloadSec.HasValue)
                    {
                        _pendingExfilEntry.ExfilUnloadSec = unloadSec;
                    }
                }
            }
        }
    }

    internal void Tick2Hz(ref WorldScalars scalars, string screenType = null)
    {
        bool inRaid = scalars.InRaid;
        if (!inRaid && !_wasInRaid)
        {
            if (IsRaidLoadingScreen(screenType))
            {
                if (!_inRaidLoadPhase)
                {
                    _inRaidLoadPhase = true;
                    _loadSignalAt = Time.realtimeSinceStartup;
                }
            }
            else if (IsIdleMenuOrHideoutScreen(screenType))
            {
                _inRaidLoadPhase = false;
                _loadSignalAt = -1f;
            }
        }

        if (inRaid && !_wasInRaid)
        {
            _wasInRaid = true;
            _inRaidLoadPhase = false;
            float now = Time.realtimeSinceStartup;
            double? loadSec = _loadSignalAt >= 0f ? Math.Max(0.0, now - _loadSignalAt) : (double?)null;
            _loadSignalAt = -1f;

            var snap = CaptureLightweightMemory();
            var entry = new SessionRaidEntry
            {
                RaidIndex = _nextRaidIndex++,
                Map = string.IsNullOrWhiteSpace(scalars.MapId) ? "unknown" : scalars.MapId,
                StartedAtUtc = DateTime.UtcNow.ToString("O"),
                StartRealtime = now,
                LoadSec = loadSec,
                StartMonoHeapMb = snap.MonoHeapMb,
                EndMonoHeapMb = snap.MonoHeapMb,
                StartPrivateMb = snap.PrivateMb,
                EndPrivateMb = snap.PrivateMb,
                StartWorkingSetMb = snap.WorkingSetMb,
                EndWorkingSetMb = snap.WorkingSetMb,
                StartNonStreamingMb = snap.NonStreamingMb,
                EndNonStreamingMb = snap.NonStreamingMb,
                StartRtMb = snap.RtMb,
                EndRtMb = snap.RtMb,
                StartTex2dCount = snap.Tex2dCount,
                EndTex2dCount = snap.Tex2dCount,
                HarmonyPatchedCount = snap.HarmonyPatchedCount,
                StartBundleCount = snap.BundleCount,
                EndBundleCount = snap.BundleCount,
                StartPoolsCount = snap.PoolsCount,
                EndPoolsCount = snap.PoolsCount,
                StartDontDestroyPoolsCount = snap.DontDestroyPoolsCount,
                EndDontDestroyPoolsCount = snap.DontDestroyPoolsCount,
                StartDxgiLocalMb = snap.DxgiLocalMb,
                EndDxgiLocalMb = snap.DxgiLocalMb,
                StartDxgiNonlocalMb = snap.DxgiNonlocalMb,
                EndDxgiNonlocalMb = snap.DxgiNonlocalMb,
                StartMipUploadCount = snap.MipUploadCount,
                EndMipUploadCount = snap.MipUploadCount
            };

            lock (_sync)
            {
                _currentRaid = entry;
                _pendingExfilEntry = null;
                _exfilEndedAt = -1f;
            }
        }
        else if (!inRaid && _wasInRaid)
        {
            _wasInRaid = false;
            float now = Time.realtimeSinceStartup;
            var snap = CaptureLightweightMemory();

            lock (_sync)
            {
                if (_currentRaid != null)
                {
                    _currentRaid.EndedAtUtc = DateTime.UtcNow.ToString("O");
                    _currentRaid.DurationSec = Math.Max(0.0, now - _currentRaid.StartRealtime);
                    _currentRaid.EndMonoHeapMb = snap.MonoHeapMb;
                    _currentRaid.EndPrivateMb = snap.PrivateMb;
                    _currentRaid.EndWorkingSetMb = snap.WorkingSetMb;
                    _currentRaid.EndNonStreamingMb = snap.NonStreamingMb;
                    _currentRaid.EndRtMb = snap.RtMb;
                    _currentRaid.EndTex2dCount = snap.Tex2dCount;
                    _currentRaid.HarmonyPatchedCount = snap.HarmonyPatchedCount;
                    _currentRaid.EndBundleCount = snap.BundleCount;
                    _currentRaid.EndPoolsCount = snap.PoolsCount;
                    _currentRaid.EndDontDestroyPoolsCount = snap.DontDestroyPoolsCount;
                    _currentRaid.EndDxgiLocalMb = snap.DxgiLocalMb;
                    _currentRaid.EndDxgiNonlocalMb = snap.DxgiNonlocalMb;
                    _currentRaid.EndMipUploadCount = snap.MipUploadCount;

                    if (_completedRaids.Count >= MaxStoredRaids)
                    {
                        _completedRaids.RemoveAt(0);
                    }
                    _completedRaids.Add(_currentRaid);
                    _pendingExfilEntry = _currentRaid;
                    _exfilEndedAt = now;
                    _currentRaid = null;
                }
            }
        }
    }

    internal object BuildSnapshot()
    {
        SessionRaidEntry live = null;
        List<object> completedDtos;

        lock (_sync)
        {
            completedDtos = _completedRaids.Select(r => r.ToDto()).ToList();
            if (_currentRaid != null)
            {
                live = _currentRaid;
            }
        }

        object currentDto = null;
        if (live != null)
        {
            var snap = CaptureLightweightMemory();
            live.DurationSec = Math.Max(0.0, Time.realtimeSinceStartup - live.StartRealtime);
            live.EndMonoHeapMb = snap.MonoHeapMb;
            live.EndPrivateMb = snap.PrivateMb;
            live.EndWorkingSetMb = snap.WorkingSetMb;
            live.EndNonStreamingMb = snap.NonStreamingMb;
            live.EndRtMb = snap.RtMb;
            live.EndTex2dCount = snap.Tex2dCount;
            live.HarmonyPatchedCount = snap.HarmonyPatchedCount;
            live.EndBundleCount = snap.BundleCount;
            live.EndPoolsCount = snap.PoolsCount;
            live.EndDontDestroyPoolsCount = snap.DontDestroyPoolsCount;
            live.EndDxgiLocalMb = snap.DxgiLocalMb;
            live.EndDxgiNonlocalMb = snap.DxgiNonlocalMb;
            live.EndMipUploadCount = snap.MipUploadCount;
            currentDto = live.ToDto();
        }

        return new
        {
            session_start_utc = _sessionStartUtc,
            raids_completed = completedDtos.Count,
            current_raid = currentDto,
            raids = completedDtos
        };
    }

    private struct MemSnap
    {
        public double MonoHeapMb;
        public double PrivateMb;
        public double WorkingSetMb;
        public double NonStreamingMb;
        public double? RtMb;
        public int Tex2dCount;
        public int HarmonyPatchedCount;
        public int BundleCount;
        public int? PoolsCount;
        public int? DontDestroyPoolsCount;
        public double? DxgiLocalMb;
        public double? DxgiNonlocalMb;
        public ulong MipUploadCount;
    }

    private static MemSnap CaptureLightweightMemory()
    {
        var snap = new MemSnap();
        try { snap.MonoHeapMb = Profiler.GetMonoUsedSizeLong() / BytesPerMb; } catch { }
        try { snap.NonStreamingMb = Texture.nonStreamingTextureMemory / BytesPerMb; } catch { }
        try { snap.MipUploadCount = Texture.streamingMipmapUploadCount; } catch { }
        try
        {
            snap.Tex2dCount = (int)(Texture.streamingTextureCount + Texture.nonStreamingTextureCount);
        }
        catch { }
        try
        {
            int bcnt = 0;
            foreach (var _ in AssetBundle.GetAllLoadedAssetBundles()) bcnt++;
            snap.BundleCount = bcnt;
        }
        catch { }
        try
        {
            if (Comfort.Common.Singleton<EFT.ObjectsFactory>.Instantiated && Comfort.Common.Singleton<EFT.ObjectsFactory>.Instance?._pools != null)
            {
                int totalPools = 0, ddPools = 0;
                foreach (var kv in Comfort.Common.Singleton<EFT.ObjectsFactory>.Instance._pools)
                {
                    var dict = kv.Value?.PoolsDictionary;
                    if (dict == null) continue;
                    foreach (var pk in dict)
                    {
                        totalPools++;
                        if (pk.Value != null && pk.Value.DontDestroy) ddPools++;
                    }
                }
                snap.PoolsCount = totalPools;
                snap.DontDestroyPoolsCount = ddPools;
            }
        }
        catch { }
        try
        {
            if (HangWatchdog.TryQueryVramInfo(out double localMb, out _, out double nonlocalMb, out _))
            {
                snap.DxgiLocalMb = localMb;
                snap.DxgiNonlocalMb = nonlocalMb;
            }
        }
        catch { }

        try
        {
            ReplaySnapshotBundler.QueryProcessMemoryBytes(out long wsBytes, out long privBytes);
            if (wsBytes > 0) snap.WorkingSetMb = wsBytes / BytesPerMb;
            if (privBytes > 0) snap.PrivateMb = privBytes / BytesPerMb;
        }
        catch { }

        // Use cached shared RT list if running inside F10 bundle; leave null otherwise to avoid bogus 0.0 deltas.
        snap.RtMb = null;
        try
        {
            var sharedRts = Domains.RenderShadowsDomain.SharedRenderTexturesForBundle;
            if (sharedRts != null)
            {
                long rtBytes = 0;
                for (int i = 0; i < sharedRts.Length; i++)
                {
                    var rt = sharedRts[i];
                    if (rt != null && rt.IsCreated())
                    {
                        rtBytes += Profiler.GetRuntimeMemorySizeLong(rt);
                    }
                }
                snap.RtMb = rtBytes / BytesPerMb;
            }
        }
        catch { }
        try
        {
            var patched = Harmony.GetAllPatchedMethods();
            if (patched != null)
            {
                int count = 0;
                foreach (var _ in patched) count++;
                snap.HarmonyPatchedCount = count;
            }
        }
        catch { }

        return snap;
    }
}
