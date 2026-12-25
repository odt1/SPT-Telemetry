using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using EFT.CameraControl;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using System.Text.Json.Serialization;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace OdtTelemetry.Core;

internal struct FrameSample
{
    public long QpcTicks;
    public int Frame;
    public double TimeSec;
    public int PhaseIdx;
    public byte IsSettle;

    public float DtMs;
    public float MainThreadMs;

    public int DrawCalls;
    public int SetPass;
    public int ShadowCasters;
    public int Batches;
    public int SkinnedMeshes;

    public byte CamCount;
    public float MainTotalMs;
    public float MainCullMs;
    public float MainDrawMs;
    public float OpticTotalMs;
    public float OpticCullMs;
    public float OpticDrawMs;
    public float OtherCamsMs;

    public float StageEarlyMs;
    public float StageFixedMs;
    public float StageUpdateMs;
    public float StagePreLateMs;
    public float StagePostLateMs;

    public int GcGen0Delta;
    public float MonoHeapMb;
    public byte GcModeEnabled;

    public byte IsScoped;
    public float CamTurnDeg;

    public float PosX;
    public float PosY;
    public float PosZ;
    public float Yaw;
    public float Pitch;

    public float SunAltDeg;
    public float Clouds;
    public float Fog;
    public float Rain;
    public float SunIntensity;
    public sbyte SunShadowsMode;
    public sbyte ShadowCascades;
    public float ShadowDist;
    public float LodBias;
    public sbyte Indoor;

    public short BotsAlive;
    public short BotsActive;
    public short BotsCombat;
    public short BotsVisible;
    public short BotsWithin30m;
    public short BotsWithin80m;
    public short BotsLoading;
    public short BotsDelayed;
    public short RagdollsActive;
    public short AnimatorsActive;
    public int SmoothieLodSkipped;
    public int DistantShadowRemaining;

    public float RenderThreadMs;
    public float StagePresentWaitMs;
    public float VramLocalMb;
    public float VramNonlocalMb;
    public float VramBudgetMb;
    public short GpuUtilPct;
    public short GpuClockMhz;
    public short GpuTempC;
    public ulong GpuThrottleMask;
    public short PhysicsBodies;
    public sbyte PhysicsSimActive;
    public short BotsDormant;
    public int FirstChanceExcRate;
}

internal sealed class CaptureHandle
{
    public string Id { get; set; }
    public string Directory { get; set; }
    public string Tag { get; set; }
    public long StartQpc { get; set; }
    public long StopQpc { get; set; }
    public int FrameCount { get; set; }
    public string FramesCsvPath { get; set; }
    public string EventsJsonlPath { get; set; }
    public string ManifestPath { get; set; }
    public string SnapshotsDir { get; set; }
    public string LogsDir { get; set; }
    public string ArchivePath { get; set; }
    public long ArchiveBytes { get; set; }
    public bool DiagnosticsIncluded { get; set; }
    public bool LogsIncluded { get; set; }
    public bool ArchiveIncluded { get; set; }
    [JsonIgnore]
    internal string[] PendingEventLines { get; set; }
}

// Zero-alloc per-frame flight recorder + explicit capture accumulator.
// Aligns Unity ProfilerRecorder LastValue (1-frame lag) by committing the pending frame
// at the start of the subsequent Update(), and uses a fixed depth-16 camera stack to survive
// nested Camera.Render() calls (e.g., AreaLight.UpdateShadowmap inside MainCamera).
internal sealed class RingRecorder
{
    internal static readonly double TicksToMs = 1000.0 / QpcClock.Frequency;
    internal static readonly double TicksToSec = 1.0 / QpcClock.Frequency;

    private readonly object _sync = new();
    private FrameSample[] _ring;
    private int _ringCapacity;
    private int _ringHead;
    private int _ringCount;
    private long _originQpc;

    private bool _recordersActive;
    private ProfilerRecorder _recMainThread;
    private ProfilerRecorder _recRenderThread;
    private ProfilerRecorder _recDrawCalls;
    private ProfilerRecorder _recSetPass;
    private ProfilerRecorder _recShadowCasters;
    private ProfilerRecorder _recBatches;
    private ProfilerRecorder _recSkinnedMeshes;
    private ProfilerRecorder _recGcCollect;
    private bool _validMainThread;
    private bool _validRenderThread;
    private bool _validDrawCalls;
    private bool _validSetPass;
    private bool _validShadowCasters;
    private bool _validBatches;
    private bool _validSkinnedMeshes;
    private bool _validGcCollect;
    private long _lastBoehmUsedBytes;

    // Nested camera stack (depth 16, zero alloc, keyed by native IL2CPP Pointer to avoid wrapper identity mismatch)
    private const int MaxCamDepth = 16;
    private readonly IntPtr[] _camPtrStack = new IntPtr[MaxCamDepth];
    private readonly byte[] _camKindStack = new byte[MaxCamDepth]; // 1=Main, 2=Optic, 3=Other
    private readonly long[] _camPreCullTicks = new long[MaxCamDepth];
    private readonly long[] _camPreRenderTicks = new long[MaxCamDepth];
    private readonly long[] _camChildCullTicks = new long[MaxCamDepth];
    private readonly long[] _camChildDrawTicks = new long[MaxCamDepth];
    private readonly Dictionary<int, byte> _camKindCache = new(32);
    private int _camDepth;
    private bool _camerasHooked;
    private bool _sceneHooked;
    private Camera.CameraCallback _onPreCullCb;
    private Camera.CameraCallback _onPreRenderCb;
    private Camera.CameraCallback _onPostRenderCb;
    private readonly List<PlayerLoopSystem.UpdateFunction> _retainedLoopDelegates = new();

    private long _accMainTotalTicks;
    private long _accMainCullTicks;
    private long _accMainDrawTicks;
    private long _accOpticTotalTicks;
    private long _accOpticCullTicks;
    private long _accOpticDrawTicks;
    private long _accOtherCamsTicks;
    private long _accFinishRenderCamsTicks;
    private int _accCamCount;

    private bool _hasPrevMainRot;
    private Quaternion _prevMainRot = Quaternion.identity;
    private float _frameCamTurnDeg;

    // Pending frame commit (for 1-frame ProfilerRecorder lag alignment)
    private bool _hasPending;
    private long _pendingStartQpc;
    private long _lastFrameQpc;
    private int _pendingFrame;
    private int _pendingGcGen0;
    private int _pendingPhaseIdx = -1;
    private byte _pendingIsSettle;
    private long _pendingStageEarlyTicks;
    private long _pendingStageFixedTicks;
    private long _nextStageEarlyTicks;
    private long _nextStageFixedTicks;

    // Active capture buffer (chunked 4096-frame blocks eliminate LOH resize spikes on long runs)
    private const int CaptureChunkSize = 4096;
    private volatile bool _capturing;
    private volatile CaptureHandle _activeCapture;
    private List<FrameSample[]> _captureChunks;
    private int _captureTotalCount;
    private volatile int _currentPhaseIdx = -1;
    private volatile byte _currentIsSettle;

    // Optional PlayerLoop 5-phase timing + FinishFrameRendering/Present split (surgical attach/detach; never replaces other mods' loops)
    private volatile bool _playerLoopActive;
    private bool _hasFinishRenderMarkers;
    private readonly long[] _phaseTicks = new long[5]; // Early, Fixed, Update, PreLate, PostLate
    private long _finishRenderTicks;
    private long _finishRenderStartQpc;
    private int _activeLoopPhase = -1;
    private long _loopPhaseStartQpc;
    private int _loopSilentFrames;
    private long _lastLoopRestoreQpc;
    private bool _alwaysTimeLoop;

    // Cached 2 Hz scalars
    private WorldScalars _scalars = WorldScalars.CreateDefault();
    private long _next2HzQpc;
    private long _lastAutoHitchQpc;
    private volatile bool _suppressNextHitchFrame;
    private readonly List<Task> _pendingReplayWrites = new();

    // Rolling quick stats (last 120 frames, reusable zero-alloc scratch buffer)
    private readonly float[] _recentDt = new float[120];
    private readonly float[] _recentScratch = new float[120];
    private int _recentHead;
    private int _recentCount;

    internal long OriginQpc => _originQpc;
    internal bool IsCapturing => _capturing;
    internal CaptureHandle ActiveCapture => _activeCapture;
    internal WorldScalars LatestScalars => _scalars;
    internal int ActivePhaseIdx => _currentPhaseIdx;
    internal bool ActiveIsSettle => _currentIsSettle != 0;

    internal void Initialize(int ringCapacity, bool enableFlightRecorder, bool alwaysTimePlayerLoop)
    {
        _originQpc = QpcClock.Now();
        _ringCapacity = Math.Max(1024, Math.Min(ringCapacity, 360000));
        _ring = new FrameSample[_ringCapacity];
        _ringHead = 0;
        _ringCount = 0;
        _alwaysTimeLoop = alwaysTimePlayerLoop;

        if (enableFlightRecorder)
        {
            SetRecordersActive(true);
            if (alwaysTimePlayerLoop)
            {
                EnablePlayerLoopTiming(true);
            }
        }

        if (!_sceneHooked)
        {
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            _sceneHooked = true;
        }
    }

    private void OnSceneUnloaded(Scene scene)
    {
        _camKindCache.Clear();
        _hasPrevMainRot = false;
    }

    internal void SetAlwaysTimeLoop(bool alwaysTimeLoop, bool flightRecorderEnabled = true)
    {
        _alwaysTimeLoop = alwaysTimeLoop;
        if (alwaysTimeLoop && (flightRecorderEnabled || _capturing))
        {
            if (!_playerLoopActive) EnablePlayerLoopTiming(true);
        }
        else if (!alwaysTimeLoop && !_capturing && _playerLoopActive)
        {
            EnablePlayerLoopTiming(false);
        }
    }

    internal void SetPhase(int phaseIdx, bool isSettle)
    {
        _currentPhaseIdx = phaseIdx;
        _currentIsSettle = isSettle ? (byte)1 : (byte)0;
    }

    internal void ClearPhase()
    {
        _currentPhaseIdx = -1;
        _currentIsSettle = 0;
    }

    // Step A of Update() (runs BEFORE BenchRunner.Tick / PollHotkeys):
    // Commits Frame N-1 using previously stashed Early/Fixed stage ticks for Frame N-1 while
    // stashing the just-finished Frame N Early/Fixed ticks for BeginNextFrame().
    internal void CommitPendingFrame(float autoHitchMs, byte gcModeEnabled, long nowQpc)
    {
        if (_playerLoopActive)
        {
            _nextStageEarlyTicks = _phaseTicks[0];
            _nextStageFixedTicks = _phaseTicks[1];
        }
        else
        {
            _nextStageEarlyTicks = 0;
            _nextStageFixedTicks = 0;
        }

        if (!_hasPending)
        {
            _lastFrameQpc = 0;
            return;
        }
        _hasPending = false;

        long dtBaseQpc = _lastFrameQpc > 0 ? _lastFrameQpc : _pendingStartQpc;
        float dtMs = (float)((nowQpc - dtBaseQpc) * TicksToMs);
        _lastFrameQpc = nowQpc;

        int curGc0 = GC.CollectionCount(0);
        int coreClrGcDelta = Math.Max(0, curGc0 - _pendingGcGen0);
        long boehmUsedBytesNow = 0L;
        bool hasBoehmNow = Il2CppSymbolResolver.TryReadBoehmGcBytes(out boehmUsedBytesNow, out _, out _);
        int boehmGcHit = 0;
        if (_validGcCollect && _recGcCollect.Count > 0 && _recGcCollect.LastValue > 0)
        {
            boehmGcHit = 1;
        }
        else if (hasBoehmNow && _lastBoehmUsedBytes > 0 && (boehmUsedBytesNow + 1_048_576L) < _lastBoehmUsedBytes)
        {
            // >1 MB downward step on IL2CPP Boehm heap indicates a game-heap GC collection on this frame
            boehmGcHit = 1;
        }
        if (hasBoehmNow) _lastBoehmUsedBytes = boehmUsedBytesNow;
        int gcDelta = boehmGcHit + coreClrGcDelta;

        long stageEarly = _pendingStageEarlyTicks;
        long stageFixed = _pendingStageFixedTicks;
        long stageUpdate = _phaseTicks[2];
        long stagePreLate = _phaseTicks[3];
        long stagePostLate = _phaseTicks[4];
        long totalLoopTicks = stageEarly + stageFixed + stageUpdate + stagePreLate + stagePostLate;
        bool hasLoopSample = _playerLoopActive && totalLoopTicks > 0;
        float stagePresentWaitMs = -1f;
        if (hasLoopSample && _hasFinishRenderMarkers && _finishRenderTicks > 0)
        {
            double finishMs = _finishRenderTicks * TicksToMs;
            double camsMs = _accFinishRenderCamsTicks * TicksToMs;
            stagePresentWaitMs = (float)Math.Max(0.0, finishMs - camsMs);
        }

        var sample = new FrameSample
        {
            QpcTicks = _pendingStartQpc,
            Frame = _pendingFrame,
            TimeSec = (_pendingStartQpc - _originQpc) * TicksToSec,
            PhaseIdx = _pendingPhaseIdx,
            IsSettle = _pendingIsSettle,

            DtMs = dtMs,
            MainThreadMs = (_validMainThread && _recMainThread.Count > 0) ? (float)(_recMainThread.LastValue * 1e-6) : -1f,

            DrawCalls = (_validDrawCalls && _recDrawCalls.Count > 0) ? (int)_recDrawCalls.LastValue : -1,
            SetPass = (_validSetPass && _recSetPass.Count > 0) ? (int)_recSetPass.LastValue : -1,
            ShadowCasters = (_validShadowCasters && _recShadowCasters.Count > 0) ? (int)_recShadowCasters.LastValue : -1,
            Batches = (_validBatches && _recBatches.Count > 0) ? (int)_recBatches.LastValue : -1,
            SkinnedMeshes = (_validSkinnedMeshes && _recSkinnedMeshes.Count > 0) ? (int)_recSkinnedMeshes.LastValue : -1,

            CamCount = (byte)Math.Min(_accCamCount, 255),
            MainTotalMs = (float)(_accMainTotalTicks * TicksToMs),
            MainCullMs = (float)(_accMainCullTicks * TicksToMs),
            MainDrawMs = (float)(_accMainDrawTicks * TicksToMs),
            OpticTotalMs = (float)(_accOpticTotalTicks * TicksToMs),
            OpticCullMs = (float)(_accOpticCullTicks * TicksToMs),
            OpticDrawMs = (float)(_accOpticDrawTicks * TicksToMs),
            OtherCamsMs = (float)(_accOtherCamsTicks * TicksToMs),

            StageEarlyMs = hasLoopSample ? (float)(stageEarly * TicksToMs) : -1f,
            StageFixedMs = hasLoopSample ? (float)(stageFixed * TicksToMs) : -1f,
            StageUpdateMs = hasLoopSample ? (float)(stageUpdate * TicksToMs) : -1f,
            StagePreLateMs = hasLoopSample ? (float)(stagePreLate * TicksToMs) : -1f,
            StagePostLateMs = hasLoopSample ? (float)(stagePostLate * TicksToMs) : -1f,

            GcGen0Delta = gcDelta,
            MonoHeapMb = hasBoehmNow ? (float)(boehmUsedBytesNow / 1048576.0) : (float)Il2CppSymbolResolver.GetBoehmUsedMb(),
            GcModeEnabled = gcModeEnabled,

            IsScoped = (_scalars.IsScoped || _accOpticTotalTicks > 0) ? (byte)1 : (byte)0,
            CamTurnDeg = _frameCamTurnDeg,

            PosX = _scalars.PosX,
            PosY = _scalars.PosY,
            PosZ = _scalars.PosZ,
            Yaw = _scalars.Yaw,
            Pitch = _scalars.Pitch,

            SunAltDeg = _scalars.SunAltDeg,
            Clouds = _scalars.Clouds,
            Fog = _scalars.Fog,
            Rain = _scalars.Rain,
            SunIntensity = _scalars.SunIntensity,
            SunShadowsMode = (sbyte)_scalars.SunShadowsMode,
            ShadowCascades = (sbyte)_scalars.ShadowCascades,
            ShadowDist = _scalars.ShadowDist,
            LodBias = _scalars.LodBias,
            Indoor = (sbyte)_scalars.Indoor,

            BotsAlive = (short)Math.Min(_scalars.BotsAlive, short.MaxValue),
            BotsActive = (short)Math.Min(_scalars.BotsActive, short.MaxValue),
            BotsCombat = (short)Math.Min(_scalars.BotsCombat, short.MaxValue),
            BotsVisible = (short)Math.Min(_scalars.BotsVisible, short.MaxValue),
            BotsWithin30m = (short)Math.Min(_scalars.BotsWithin30m, short.MaxValue),
            BotsWithin80m = (short)Math.Min(_scalars.BotsWithin80m, short.MaxValue),
            BotsLoading = (short)Math.Min(_scalars.BotsLoading, short.MaxValue),
            BotsDelayed = (short)Math.Min(_scalars.BotsDelayed, short.MaxValue),
            RagdollsActive = (short)Math.Min(_scalars.RagdollsActive, short.MaxValue),
            AnimatorsActive = (short)Math.Min(_scalars.AnimatorsActive, short.MaxValue),
            SmoothieLodSkipped = _scalars.SmoothieLodSkipped,
            DistantShadowRemaining = _scalars.DistantShadowRemaining,

            RenderThreadMs = (_validRenderThread && _recRenderThread.Count > 0) ? (float)(_recRenderThread.LastValue * 1e-6) : -1f,
            StagePresentWaitMs = stagePresentWaitMs,
            VramLocalMb = _scalars.VramLocalMb,
            VramNonlocalMb = _scalars.VramNonlocalMb,
            VramBudgetMb = _scalars.VramBudgetMb,
            GpuUtilPct = _scalars.GpuUtilPct,
            GpuClockMhz = _scalars.GpuClockMhz,
            GpuTempC = _scalars.GpuTempC,
            GpuThrottleMask = _scalars.GpuThrottleMask,
            PhysicsBodies = _scalars.PhysicsBodies,
            PhysicsSimActive = _scalars.PhysicsSimActive,
            BotsDormant = _scalars.BotsDormant,
            FirstChanceExcRate = _scalars.FirstChanceExcRate
        };

        lock (_sync)
        {
            _ring[_ringHead] = sample;
            _ringHead = (_ringHead + 1) % _ringCapacity;
            if (_ringCount < _ringCapacity) _ringCount++;

            if (_capturing && _activeCapture != null && _captureChunks != null && _pendingStartQpc >= _activeCapture.StartQpc)
            {
                int chunkIdx = _captureTotalCount / CaptureChunkSize;
                int offset = _captureTotalCount % CaptureChunkSize;
                if (chunkIdx >= _captureChunks.Count)
                {
                    _captureChunks.Add(new FrameSample[CaptureChunkSize]);
                }
                _captureChunks[chunkIdx][offset] = sample;
                _captureTotalCount++;
            }

            _recentDt[_recentHead] = dtMs;
            _recentHead = (_recentHead + 1) % _recentDt.Length;
            if (_recentCount < _recentDt.Length) _recentCount++;
        }

        bool suppressHitch = _suppressNextHitchFrame;
        if (suppressHitch) _suppressNextHitchFrame = false;

        if (!suppressHitch && autoHitchMs > 0f && dtMs >= autoHitchMs
            && (_lastAutoHitchQpc == 0 || (nowQpc - _lastAutoHitchQpc) > QpcClock.Frequency * 2L))
        {
            _lastAutoHitchQpc = nowQpc;
            EventBus.Emit("hitch", "recorder", new
            {
                dt_ms = Math.Round(dtMs, 2),
                gc_gen0_delta = gcDelta,
                shadow_casters = sample.ShadowCasters,
                bots_alive = sample.BotsAlive,
                is_scoped = sample.IsScoped != 0
            }, _pendingFrame, mirrorEtw: true);
        }

        if (_playerLoopActive)
        {
            bool postLateOk = stagePostLate > 0 && (!_hasFinishRenderMarkers || _accCamCount == 0 || _finishRenderTicks > 0);
            CheckPlayerLoopAlive(totalLoopTicks > 0 && postLateOk, nowQpc);
        }
    }

    // Step B of Update() (runs AFTER BenchRunner.Tick / SurgicalProbeRunner.Tick / PollHotkeys):
    // Always refreshes 2 Hz world scalars & domain watchdogs, then prepares Frame N accumulators
    // and snapshots the active phase/settle tags after any phase transitions.
    internal void BeginNextFrame(TelemetryRegistry registry, bool flightRecorderEnabled, int frame, long nowQpc)
    {
        // Always tick 2 Hz domains (LeakWatchdogDomain, BotsDomain, etc.) even when flight recorder is off.
        if (nowQpc >= _next2HzQpc)
        {
            _next2HzQpc = nowQpc + (QpcClock.Frequency / 2L);
            registry.Tick2Hz(ref _scalars);
        }

        if (!flightRecorderEnabled && !_capturing)
        {
            if (_recordersActive) SetRecordersActive(false);
            if (_playerLoopActive) EnablePlayerLoopTiming(false);
            _hasPending = false;
            _lastFrameQpc = 0;
            _pendingStageEarlyTicks = 0;
            _pendingStageFixedTicks = 0;
            _nextStageEarlyTicks = 0;
            _nextStageFixedTicks = 0;
            return;
        }

        if (!_recordersActive)
        {
            SetRecordersActive(true);
        }
        if (_alwaysTimeLoop && !_playerLoopActive)
        {
            EnablePlayerLoopTiming(true);
        }

        // Reset per-frame accumulators and release any Camera references left on the stack.
        _accMainTotalTicks = 0;
        _accMainCullTicks = 0;
        _accMainDrawTicks = 0;
        _accOpticTotalTicks = 0;
        _accOpticCullTicks = 0;
        _accOpticDrawTicks = 0;
        _accOtherCamsTicks = 0;
        _accFinishRenderCamsTicks = 0;
        _accCamCount = 0;
        for (int i = 0; i < _camDepth; i++)
        {
            _camPtrStack[i] = IntPtr.Zero;
            _camChildCullTicks[i] = 0;
            _camChildDrawTicks[i] = 0;
        }
        _camDepth = 0;
        _frameCamTurnDeg = 0f;

        _pendingStageEarlyTicks = _nextStageEarlyTicks;
        _pendingStageFixedTicks = _nextStageFixedTicks;
        _nextStageEarlyTicks = 0;
        _nextStageFixedTicks = 0;
        for (int i = 0; i < 5; i++) _phaseTicks[i] = 0;
        _finishRenderTicks = 0;
        _finishRenderStartQpc = 0;

        _pendingStartQpc = QpcClock.Now();
        _pendingFrame = frame;
        _pendingGcGen0 = GC.CollectionCount(0);
        _pendingPhaseIdx = _currentPhaseIdx;
        _pendingIsSettle = _currentIsSettle;
        _hasPending = true;
    }

    internal CaptureHandle StartCapture(string capturesRoot, string tag, bool enablePlayerLoop)
    {
        if (_capturing)
        {
            throw new InvalidOperationException($"Capture '{_activeCapture?.Id}' is already running.");
        }

        string safeTag = SanitizeToken(string.IsNullOrWhiteSpace(tag) ? "capture" : tag);
        string map = SanitizeToken(string.IsNullOrEmpty(_scalars.MapId) ? "menu" : _scalars.MapId);
        string baseId = $"{DateTime.Now:yyyyMMdd-HHmmss}_{map}_{safeTag}";
        var (id, dir) = AllocateCaptureDir(capturesRoot, baseId);

        var handle = new CaptureHandle
        {
            Id = id,
            Directory = dir,
            Tag = safeTag,
            StartQpc = QpcClock.Now(),
            FramesCsvPath = Path.Combine(dir, "frames.csv"),
            EventsJsonlPath = Path.Combine(dir, "events.jsonl")
        };

        SetRecordersActive(true);
        if (enablePlayerLoop && !_playerLoopActive)
        {
            EnablePlayerLoopTiming(true);
        }

        EventBus.BeginCaptureStream(handle.EventsJsonlPath);
        EtwEmitter.Emit("CaptureStart", id);
        EventBus.Emit("capture_start", "recorder", new { id, tag = safeTag, map });

        lock (_sync)
        {
            _captureChunks = new List<FrameSample[]> { new FrameSample[CaptureChunkSize] };
            _captureTotalCount = 0;
            _activeCapture = handle;
            _capturing = true;
        }

        HudBanner.SetPersistent("capture", $"CAPTURING {safeTag}");
        return handle;
    }

    internal CaptureHandle StopCaptureSnapshot(out FrameSample[] snapshot)
    {
        CaptureHandle handle;
        List<FrameSample[]> chunks;
        int totalCount;
        lock (_sync)
        {
            if (!_capturing || _activeCapture == null)
            {
                throw new InvalidOperationException("No active capture to stop.");
            }
            _capturing = false;
            handle = _activeCapture;
            _activeCapture = null;
            chunks = _captureChunks;
            totalCount = _captureTotalCount;
            _captureChunks = null;
            _captureTotalCount = 0;
        }

        snapshot = FlattenCaptureChunks(chunks, totalCount);
        handle.StopQpc = QpcClock.Now();
        handle.FrameCount = snapshot.Length;

        EtwEmitter.Emit("CaptureStop", handle.Id);
        EventBus.Emit("capture_stop", "recorder", new { id = handle.Id, frames = snapshot.Length });
        EventBus.EndCaptureStream();

        if (!_alwaysTimeLoop && _playerLoopActive)
        {
            EnablePlayerLoopTiming(false);
        }

        ClearPhase();
        HudBanner.SetPersistent("capture", null);
        HudBanner.Flash($"Saved {snapshot.Length} frames -> {handle.Id}", 3.0f);
        return handle;
    }

    internal CaptureHandle StopCapture()
    {
        var handle = StopCaptureSnapshot(out var snapshot);
        WriteFramesCsv(handle.FramesCsvPath, snapshot);
        return handle;
    }

    internal CaptureHandle FlushReplaySnapshot(
        string capturesRoot,
        float seconds,
        string tag,
        out FrameSample[] snapshot,
        bool flashHud = true,
        bool deferEventsWrite = false)
    {
        if (float.IsNaN(seconds) || float.IsInfinity(seconds))
        {
            throw new ArgumentException("Replay flush duration 'seconds' must be a finite number.", nameof(seconds));
        }
        seconds = Math.Clamp(seconds, 0f, 3600f);

        _suppressNextHitchFrame = true;
        long nowQpc = QpcClock.Now();
        long minQpc = seconds > 0f
            ? nowQpc - (long)(seconds * QpcClock.Frequency)
            : 0L;

        snapshot = CopyRingSince(minQpc);
        string safeTag = SanitizeToken(string.IsNullOrWhiteSpace(tag) ? "replay" : tag);
        string map = SanitizeToken(string.IsNullOrEmpty(_scalars.MapId) ? "menu" : _scalars.MapId);
        string baseId = $"{DateTime.Now:yyyyMMdd-HHmmss}_{map}_{safeTag}";
        var (id, dir) = AllocateCaptureDir(capturesRoot, baseId);

        long eventMinQpc = snapshot.Length > 0 ? Math.Min(snapshot[0].QpcTicks, minQpc) : minQpc;
        var handle = new CaptureHandle
        {
            Id = id,
            Directory = dir,
            Tag = safeTag,
            StartQpc = snapshot.Length > 0 ? snapshot[0].QpcTicks : minQpc,
            StopQpc = nowQpc,
            FrameCount = snapshot.Length,
            FramesCsvPath = Path.Combine(dir, "frames.csv"),
            EventsJsonlPath = Path.Combine(dir, "events.jsonl")
        };

        EventBus.Emit("replay_flush", "recorder", new
        {
            id,
            tag = safeTag,
            map,
            seconds = Math.Round(seconds, 1),
            frames = snapshot.Length
        }, mirrorEtw: true);

        string[] eventLines = EventBus.SnapshotLinesSince(eventMinQpc);
        if (deferEventsWrite)
        {
            handle.PendingEventLines = eventLines;
        }
        else
        {
            string eventsPath = handle.EventsJsonlPath;
            var t = Task.Run(() =>
            {
                try
                {
                    EventBus.WriteLinesAtomic(eventsPath, eventLines);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing replay events.jsonl ({eventsPath}): {ex.Message}");
                }
            });
            TrackBackgroundWrite(t);
        }

        if (flashHud)
        {
            HudBanner.Flash($"Flushed {snapshot.Length} frames ({seconds:0}s) -> {id}", 3.0f);
        }
        return handle;
    }

    internal CaptureHandle FlushReplay(string capturesRoot, float seconds, string tag = "replay")
    {
        var handle = FlushReplaySnapshot(capturesRoot, seconds, tag, out var snapshot, flashHud: true, deferEventsWrite: true);
        string[] eventLines = handle.PendingEventLines;
        handle.PendingEventLines = null;
        var t = Task.Run(() =>
        {
            try
            {
                WriteFramesCsv(handle.FramesCsvPath, snapshot);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] Failed writing replay CSV ({handle.FramesCsvPath}): {ex.Message}");
            }

            if (eventLines != null)
            {
                try
                {
                    EventBus.WriteLinesAtomic(handle.EventsJsonlPath, eventLines);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing replay events.jsonl ({handle.EventsJsonlPath}): {ex.Message}");
                }
            }
        });
        TrackBackgroundWrite(t);
        return handle;
    }

    private void TrackBackgroundWrite(Task task)
    {
        lock (_sync)
        {
            _pendingReplayWrites.RemoveAll(t => t.IsCompleted);
            _pendingReplayWrites.Add(task);
        }
    }

    private static (string Id, string Dir) AllocateCaptureDir(string capturesRoot, string baseId)
    {
        if (Il2CppSymbolResolver.IsHeadlessRuntime())
        {
            baseId = $"{baseId}_p{Environment.ProcessId}";
        }
        string id = baseId;
        string dir = Path.Combine(capturesRoot, id);
        int suffix = 2;
        while (Directory.Exists(dir))
        {
            id = $"{baseId}_{suffix++}";
            dir = Path.Combine(capturesRoot, id);
        }
        Directory.CreateDirectory(dir);
        return (id, dir);
    }

    private static FrameSample[] FlattenCaptureChunks(List<FrameSample[]> chunks, int totalCount)
    {
        if (chunks == null || totalCount <= 0) return Array.Empty<FrameSample>();
        var result = new FrameSample[totalCount];
        int written = 0;
        for (int c = 0; c < chunks.Count && written < totalCount; c++)
        {
            int toCopy = Math.Min(chunks[c].Length, totalCount - written);
            Array.Copy(chunks[c], 0, result, written, toCopy);
            written += toCopy;
        }
        return result;
    }

    internal FrameSample[] CopyRingSince(long minQpcTicks)
    {
        lock (_sync)
        {
            if (_ringCount == 0) return Array.Empty<FrameSample>();

            int cap = _ringCapacity;
            int count = _ringCount;
            int head = _ringHead;

            int n = 0;
            int idx = head;
            for (int i = 0; i < count; i++)
            {
                idx--;
                if (idx < 0) idx = cap - 1;
                if (_ring[idx].QpcTicks < minQpcTicks)
                {
                    break;
                }
                n++;
            }

            if (n == 0) return Array.Empty<FrameSample>();

            var result = new FrameSample[n];
            int firstIdx = (head - n + cap) % cap;
            int firstSlice = Math.Min(n, cap - firstIdx);
            Array.Copy(_ring, firstIdx, result, 0, firstSlice);
            int secondSlice = n - firstSlice;
            if (secondSlice > 0)
            {
                Array.Copy(_ring, 0, result, firstSlice, secondSlice);
            }
            return result;
        }
    }

    internal bool TryGetRollingPercentilesMs(out double p50Ms, out double p95Ms)
    {
        lock (_sync)
        {
            int n = _recentCount;
            if (n <= 0)
            {
                p50Ms = 0.0;
                p95Ms = 0.0;
                return false;
            }
            if (n > _recentScratch.Length) n = _recentScratch.Length;
            Array.Copy(_recentDt, 0, _recentScratch, 0, n);
            Array.Sort(_recentScratch, 0, n);
            p50Ms = _recentScratch[n / 2];
            p95Ms = _recentScratch[Math.Min(n - 1, (int)(n * 0.95))];
            return true;
        }
    }

    internal object GetRollingStats()
    {
        lock (_sync)
        {
            int n = _recentCount;
            if (n == 0)
            {
                return new { samples = 0, fps = 0.0, p50_ms = 0.0, p95_ms = 0.0, mean_ms = 0.0 };
            }
            if (n > _recentScratch.Length) n = _recentScratch.Length;
            Array.Copy(_recentDt, 0, _recentScratch, 0, n);
            Array.Sort(_recentScratch, 0, n);

            double sum = 0;
            for (int i = 0; i < n; i++) sum += _recentScratch[i];
            double mean = sum / n;
            double p50 = _recentScratch[n / 2];
            double p95 = _recentScratch[Math.Min(n - 1, (int)(n * 0.95))];
            return new
            {
                samples = n,
                fps = mean > 0.001 ? Math.Round(1000.0 / mean, 1) : 0.0,
                mean_ms = Math.Round(mean, 3),
                p50_ms = Math.Round(p50, 3),
                p95_ms = Math.Round(p95, 3)
            };
        }
    }

    internal void Shutdown()
    {
        if (_capturing)
        {
            try { StopCapture(); } catch { }
        }
        if (_sceneHooked)
        {
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            _sceneHooked = false;
        }
        _camKindCache.Clear();
        EnablePlayerLoopTiming(false);
        SetRecordersActive(false);

        Task[] pending;
        lock (_sync)
        {
            pending = _pendingReplayWrites.FindAll(t => t != null && !t.IsCompleted).ToArray();
            _pendingReplayWrites.Clear();
        }
        if (pending.Length > 0)
        {
            try { Task.WaitAll(pending, 2000); } catch { }
        }
    }

    private void SetRecordersActive(bool active)
    {
        if (active == _recordersActive) return;
        _recordersActive = active;
        if (active)
        {
            _recMainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 15);
            try { _recRenderThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Render Thread", 15); } catch { }
            _recDrawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count", 15);
            _recSetPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count", 15);
            _recShadowCasters = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Shadow Casters Count", 15);
            _recBatches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count", 15);
            _recSkinnedMeshes = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Visible Skinned Meshes Count", 15);
            try { _recGcCollect = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "GC.Collect", 15); } catch { }
            _validMainThread = _recMainThread.Valid;
            _validRenderThread = _recRenderThread.Valid;
            _validDrawCalls = _recDrawCalls.Valid;
            _validSetPass = _recSetPass.Valid;
            _validShadowCasters = _recShadowCasters.Valid;
            _validBatches = _recBatches.Valid;
            _validSkinnedMeshes = _recSkinnedMeshes.Valid;
            _validGcCollect = _recGcCollect.Valid;
            HookCameras(true);
        }
        else
        {
            if (_validMainThread) _recMainThread.Dispose();
            if (_validRenderThread) _recRenderThread.Dispose();
            if (_validDrawCalls) _recDrawCalls.Dispose();
            if (_validSetPass) _recSetPass.Dispose();
            if (_validShadowCasters) _recShadowCasters.Dispose();
            if (_validBatches) _recBatches.Dispose();
            if (_validSkinnedMeshes) _recSkinnedMeshes.Dispose();
            if (_validGcCollect) _recGcCollect.Dispose();
            _validMainThread = _validRenderThread = _validDrawCalls = _validSetPass =
                _validShadowCasters = _validBatches = _validSkinnedMeshes = _validGcCollect = false;
            HookCameras(false);
        }
    }

    private void HookCameras(bool on)
    {
        if (on == _camerasHooked) return;
        _camerasHooked = on;
        if (on)
        {
            _onPreCullCb ??= (Camera.CameraCallback)OnCameraPreCull;
            _onPreRenderCb ??= (Camera.CameraCallback)OnCameraPreRender;
            _onPostRenderCb ??= (Camera.CameraCallback)OnCameraPostRender;
            Camera.onPreCull += _onPreCullCb;
            Camera.onPreRender += _onPreRenderCb;
            Camera.onPostRender += _onPostRenderCb;
        }
        else
        {
            if (_onPreCullCb != null) Camera.onPreCull -= _onPreCullCb;
            if (_onPreRenderCb != null) Camera.onPreRender -= _onPreRenderCb;
            if (_onPostRenderCb != null) Camera.onPostRender -= _onPostRenderCb;
            Array.Clear(_camPtrStack, 0, MaxCamDepth);
            Array.Clear(_camChildCullTicks, 0, MaxCamDepth);
            Array.Clear(_camChildDrawTicks, 0, MaxCamDepth);
            _camDepth = 0;
        }
    }

    private byte ClassifyCamera(Camera cam)
    {
        if (cam is null || cam.Pointer == IntPtr.Zero) return 3;

        int id = cam.GetInstanceID();
        if (_camKindCache.TryGetValue(id, out byte cached))
        {
            return cached;
        }

        if (_camKindCache.Count > 256)
        {
            _camKindCache.Clear();
        }

        byte kind = 3;
        IntPtr camPtr = cam.Pointer;
        try
        {
            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                var mgr = CameraManager.Instance;
                var mainCam = mgr.Camera;
                if (mainCam != null && mainCam.Pointer == camPtr) kind = 1;
                else
                {
                    var opticCam = mgr.OpticCameraManager?.Camera;
                    if (opticCam != null && opticCam.Pointer == camPtr) kind = 2;
                }
            }
        }
        catch { }

        if (kind == 3)
        {
            string name = cam.name;
            if (string.Equals(name, "FPS Camera", StringComparison.Ordinal)) kind = 1;
            else if (string.Equals(name, "BaseOpticCamera", StringComparison.Ordinal)) kind = 2;
        }

        _camKindCache[id] = kind;
        return kind;
    }

    private static float ComputeQuaternionAngleDeg(in Quaternion a, in Quaternion b)
    {
        float dot = MathF.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w);
        if (dot >= 0.999999f) return 0f;
        return MathF.Acos(Math.Min(1f, dot)) * (2f * 180f / MathF.PI);
    }

    private void OnCameraPreCull(Camera cam)
    {
        if (cam is null || cam.Pointer == IntPtr.Zero) return;
        long now = QpcClock.Now();
        byte kind = ClassifyCamera(cam);
        _accCamCount++;

        if (kind == 1)
        {
            cam.transform.GetPositionAndRotation(out _, out var rot);
            if (_hasPrevMainRot)
            {
                _frameCamTurnDeg = ComputeQuaternionAngleDeg(_prevMainRot, rot);
            }
            _prevMainRot = rot;
            _hasPrevMainRot = true;
        }

        if (_camDepth < MaxCamDepth)
        {
            _camPtrStack[_camDepth] = cam.Pointer;
            _camKindStack[_camDepth] = kind;
            _camPreCullTicks[_camDepth] = now;
            _camPreRenderTicks[_camDepth] = 0;
            _camChildCullTicks[_camDepth] = 0;
            _camChildDrawTicks[_camDepth] = 0;
            _camDepth++;
        }
    }

    private void OnCameraPreRender(Camera cam)
    {
        if (cam is null || _camDepth <= 0 || cam.Pointer == IntPtr.Zero) return;
        long now = QpcClock.Now();
        IntPtr camPtr = cam.Pointer;
        for (int i = _camDepth - 1; i >= 0; i--)
        {
            if (_camPtrStack[i] == camPtr)
            {
                _camPreRenderTicks[i] = now;
                return;
            }
        }
    }

    private void OnCameraPostRender(Camera cam)
    {
        if (cam is null || _camDepth <= 0 || cam.Pointer == IntPtr.Zero) return;
        long now = QpcClock.Now();
        IntPtr camPtr = cam.Pointer;
        int idx = -1;
        for (int i = _camDepth - 1; i >= 0; i--)
        {
            if (_camPtrStack[i] == camPtr)
            {
                idx = i;
                break;
            }
        }
        if (idx < 0) return;

        byte kind = _camKindStack[idx];
        long preCull = _camPreCullTicks[idx];
        long preRender = _camPreRenderTicks[idx];
        long childCullTicks = _camChildCullTicks[idx];
        long childDrawTicks = _camChildDrawTicks[idx];
        long childTotalTicks = childCullTicks + childDrawTicks;

        long rawTotal = Math.Max(0, now - preCull);
        long total = Math.Max(0, rawTotal - childTotalTicks);
        long cull;
        long draw;
        if (preRender > preCull)
        {
            long rawCull = preRender - preCull;
            long rawDraw = Math.Max(0, now - preRender);
            cull = Math.Max(0, rawCull - childCullTicks);
            draw = Math.Max(0, rawDraw - childDrawTicks);
        }
        else
        {
            cull = 0;
            draw = total;
        }

        // Pop stack back to idx (handles nested ShadowmapCamera cleanly).
        for (int i = idx; i < _camDepth; i++)
        {
            _camPtrStack[i] = IntPtr.Zero;
            _camChildCullTicks[i] = 0;
            _camChildDrawTicks[i] = 0;
        }
        _camDepth = idx;

        // Subtract nested camera wall duration from the enclosing parent camera's active phase (cull vs draw).
        if (_camDepth > 0)
        {
            int parent = _camDepth - 1;
            if (_camPreRenderTicks[parent] == 0)
            {
                _camChildCullTicks[parent] += rawTotal;
            }
            else
            {
                _camChildDrawTicks[parent] += rawTotal;
            }
        }

        if (kind == 1)
        {
            _accMainTotalTicks += total;
            _accMainCullTicks += cull;
            _accMainDrawTicks += draw;
        }
        else if (kind == 2)
        {
            _accOpticTotalTicks += total;
            _accOpticCullTicks += cull;
            _accOpticDrawTicks += draw;
        }
        else
        {
            _accOtherCamsTicks += total;
        }
        if (_finishRenderStartQpc > 0)
        {
            _accFinishRenderCamsTicks += total;
        }
    }

    internal void EnablePlayerLoopTiming(bool on)
    {
        if (on == _playerLoopActive) return;
        if (!on)
        {
            DetachPlayerLoopSurgical();
            _playerLoopActive = false;
            _hasFinishRenderMarkers = false;
            _activeLoopPhase = -1;
            _finishRenderStartQpc = 0;
            return;
        }

        TryAttachPlayerLoop();
    }

    private static Il2CppSystem.Type GetLoopMarkerType()
        => Il2CppType.Of<TelemetryHostBehaviour>();

    private static bool IsOwnLoopMarker(PlayerLoopSystem step, Il2CppSystem.Type markerType)
    {
        var st = step?.type;
        if (st == null || markerType == null) return false;
        return string.Equals(st.FullName, markerType.FullName, StringComparison.Ordinal);
    }

    private void DetachPlayerLoopSurgical()
    {
        try
        {
            var markerType = GetLoopMarkerType();
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var phases = loop.subSystemList;
            if (phases == null || phases.Length == 0)
            {
                _retainedLoopDelegates.Clear();
                return;
            }

            bool modified = false;
            var updated = new Il2CppReferenceArray<PlayerLoopSystem>(phases.Length);
            for (int i = 0; i < phases.Length; i++)
            {
                var phase = phases[i];
                var steps = phase.subSystemList;
                if (steps == null || steps.Length == 0)
                {
                    updated[i] = phase;
                    continue;
                }

                int ownCount = 0;
                for (int s = 0; s < steps.Length; s++)
                {
                    if (IsOwnLoopMarker(steps[s], markerType)) ownCount++;
                }

                if (ownCount == 0)
                {
                    updated[i] = phase;
                    continue;
                }

                modified = true;
                var filtered = new Il2CppReferenceArray<PlayerLoopSystem>(steps.Length - ownCount);
                int dst = 0;
                for (int s = 0; s < steps.Length; s++)
                {
                    if (IsOwnLoopMarker(steps[s], markerType)) continue;
                    filtered[dst++] = steps[s];
                }
                phase.subSystemList = filtered;
                updated[i] = phase;
            }

            if (modified)
            {
                loop.subSystemList = updated;
                PlayerLoop.SetPlayerLoop(loop);
            }
            _retainedLoopDelegates.Clear();
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] PlayerLoop surgical detach error: {ex.Message}");
        }
    }

    private void TryAttachPlayerLoop()
    {
        try
        {
            var markerType = GetLoopMarkerType();
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var phases = loop.subSystemList;
            int phaseCount = phases?.Length ?? 0;
            var wrapped = new Il2CppReferenceArray<PlayerLoopSystem>(phaseCount);
            var newDelegates = new List<PlayerLoopSystem.UpdateFunction>(16);

            bool foundFinishRender = false;
            for (int i = 0; i < phaseCount; i++)
            {
                var phase = phases[i];
                int slot = MapPhaseSlot(phase.type?.Name);
                var steps = phase.subSystemList;
                int stepCount = steps?.Length ?? 0;
                if (slot < 0)
                {
                    wrapped[i] = phase;
                    continue;
                }

                var list = new List<PlayerLoopSystem>(stepCount + 6);
                list.Add(MakeLoopMarker(markerType, slot, newDelegates));
                for (int s = 0; s < stepCount; s++)
                {
                    if (IsOwnLoopMarker(steps[s], markerType)) continue;
                    string stepName = steps[s].type?.Name;
                    bool isFinishOrPresent = slot == 4 &&
                        (string.Equals(stepName, "FinishFrameRendering", StringComparison.Ordinal) ||
                         string.Equals(stepName, "PresentAfterDraw", StringComparison.Ordinal));
                    if (isFinishOrPresent)
                    {
                        foundFinishRender = true;
                        list.Add(MakeFinishRenderBeginMarker(markerType, newDelegates));
                        list.Add(steps[s]);
                        list.Add(MakeFinishRenderEndMarker(markerType, newDelegates));
                    }
                    else
                    {
                        list.Add(steps[s]);
                    }
                }
                list.Add(MakeLoopMarker(markerType, -1, newDelegates));

                var arr = new Il2CppReferenceArray<PlayerLoopSystem>(list.Count);
                for (int k = 0; k < list.Count; k++) arr[k] = list[k];
                phase.subSystemList = arr;
                wrapped[i] = phase;
            }

            loop.subSystemList = wrapped;
            PlayerLoop.SetPlayerLoop(loop);
            _retainedLoopDelegates.Clear();
            _retainedLoopDelegates.AddRange(newDelegates);
            _playerLoopActive = true;
            _hasFinishRenderMarkers = foundFinishRender;
            _activeLoopPhase = -1;
            _finishRenderStartQpc = 0;
            _loopSilentFrames = 0;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] PlayerLoop stage timing unavailable: {ex.Message}");
            _playerLoopActive = false;
        }
    }

    private static int MapPhaseSlot(string phaseName)
    {
        if (string.IsNullOrEmpty(phaseName)) return -1;
        if (phaseName.IndexOf("EarlyUpdate", StringComparison.Ordinal) >= 0) return 0;
        if (phaseName.IndexOf("FixedUpdate", StringComparison.Ordinal) >= 0) return 1;
        if (string.Equals(phaseName, "Update", StringComparison.Ordinal)) return 2;
        if (phaseName.IndexOf("PreLateUpdate", StringComparison.Ordinal) >= 0) return 3;
        if (phaseName.IndexOf("PostLateUpdate", StringComparison.Ordinal) >= 0) return 4;
        return -1;
    }

    private PlayerLoopSystem MakeLoopMarker(
        Il2CppSystem.Type markerType,
        int slot,
        List<PlayerLoopSystem.UpdateFunction> retained)
    {
        PlayerLoopSystem.UpdateFunction del = new Action(() =>
        {
            if (!_playerLoopActive) return;
            long now = QpcClock.Now();
            if (_activeLoopPhase >= 0 && _activeLoopPhase < 5)
            {
                _phaseTicks[_activeLoopPhase] += now - _loopPhaseStartQpc;
            }
            _activeLoopPhase = slot;
            _loopPhaseStartQpc = now;
        });
        retained.Add(del);
        return new PlayerLoopSystem(markerType, null, del, IntPtr.Zero, IntPtr.Zero);
    }

    private PlayerLoopSystem MakeFinishRenderBeginMarker(
        Il2CppSystem.Type markerType,
        List<PlayerLoopSystem.UpdateFunction> retained)
    {
        PlayerLoopSystem.UpdateFunction del = new Action(() =>
        {
            if (!_playerLoopActive) return;
            _finishRenderStartQpc = QpcClock.Now();
        });
        retained.Add(del);
        return new PlayerLoopSystem(markerType, null, del, IntPtr.Zero, IntPtr.Zero);
    }

    private PlayerLoopSystem MakeFinishRenderEndMarker(
        Il2CppSystem.Type markerType,
        List<PlayerLoopSystem.UpdateFunction> retained)
    {
        PlayerLoopSystem.UpdateFunction del = new Action(() =>
        {
            if (!_playerLoopActive) return;
            long start = _finishRenderStartQpc;
            _finishRenderStartQpc = 0;
            if (start > 0)
            {
                long dt = QpcClock.Now() - start;
                if (dt > 0) _finishRenderTicks += dt;
            }
        });
        retained.Add(del);
        return new PlayerLoopSystem(markerType, null, del, IntPtr.Zero, IntPtr.Zero);
    }

    private void CheckPlayerLoopAlive(bool markersAlive, long nowQpc)
    {
        if (markersAlive)
        {
            _loopSilentFrames = 0;
            return;
        }

        _loopSilentFrames++;
        if (_loopSilentFrames >= 30 && (_lastLoopRestoreQpc == 0 || (nowQpc - _lastLoopRestoreQpc) >= QpcClock.Frequency * 5L))
        {
            _loopSilentFrames = 0;
            _lastLoopRestoreQpc = nowQpc;
            EventBus.Emit("player_loop_markers_dropped", "recorder", null, mirrorEtw: true);
            TryAttachPlayerLoop();
        }
    }

    internal static void ReplaceFileAtomic(string tempPath, string destPath)
    {
        if (File.Exists(destPath))
        {
            try
            {
                File.Replace(tempPath, destPath, destinationBackupFileName: null);
                return;
            }
            catch
            {
                try { File.Delete(destPath); } catch { }
            }
        }
        File.Move(tempPath, destPath);
    }

    internal static void WriteFramesCsv(string path, IReadOnlyList<FrameSample> samples)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmpPath = path + ".tmp";
        try
        {
            using (var sw = new StreamWriter(tmpPath, append: false, new UTF8Encoding(false), 65536))
            {
                sw.WriteLine(
                    "qpc_ticks,frame,time_s,phase_idx,is_settle," +
                    "dt_ms,main_thread_ms,draw_calls,setpass,shadow_casters,batches,skinned_meshes," +
                    "cam_count,main_total_ms,main_cull_ms,main_draw_ms,optic_total_ms,optic_cull_ms,optic_draw_ms,other_cams_ms," +
                    "stage_early_ms,stage_fixed_ms,stage_update_ms,stage_prelate_ms,stage_postlate_ms," +
                    "gc_gen0_delta,mono_heap_mb,gc_mode,is_scoped,cam_turn_deg," +
                    "pos_x,pos_y,pos_z,yaw,pitch," +
                    "sun_alt,clouds,fog,rain,sun_intensity,sun_shadows,shadow_cascades,shadow_dist,lod_bias,indoor," +
                    "bots_alive,bots_active,bots_combat,bots_visible,bots_30m,bots_80m,bots_loading,bots_delayed,ragdolls_active,animators_active,smoothie_lod_skipped,distant_shadow_rem," +
                    "render_thread_ms,stage_present_wait_ms,vram_local_mb,vram_nonlocal_mb,vram_budget_mb,gpu_util_pct,gpu_clock_mhz,gpu_temp_c,gpu_throttle_mask," +
                    "physics_bodies,physics_sim_active,bots_dormant,first_chance_exc_rate");

                var ic = CultureInfo.InvariantCulture;
                var sb = new StringBuilder(512);
                for (int i = 0; i < samples.Count; i++)
                {
                    var s = samples[i];
                    sb.Clear();
                    sb.Append(s.QpcTicks).Append(',')
                      .Append(s.Frame).Append(',')
                      .Append(s.TimeSec.ToString("F6", ic)).Append(',')
                      .Append(s.PhaseIdx).Append(',')
                      .Append(s.IsSettle).Append(',')
                      .Append(s.DtMs.ToString("F4", ic)).Append(',')
                      .Append(s.MainThreadMs.ToString("F4", ic)).Append(',')
                      .Append(s.DrawCalls).Append(',')
                      .Append(s.SetPass).Append(',')
                      .Append(s.ShadowCasters).Append(',')
                      .Append(s.Batches).Append(',')
                      .Append(s.SkinnedMeshes).Append(',')
                      .Append(s.CamCount).Append(',')
                      .Append(s.MainTotalMs.ToString("F4", ic)).Append(',')
                      .Append(s.MainCullMs.ToString("F4", ic)).Append(',')
                      .Append(s.MainDrawMs.ToString("F4", ic)).Append(',')
                      .Append(s.OpticTotalMs.ToString("F4", ic)).Append(',')
                      .Append(s.OpticCullMs.ToString("F4", ic)).Append(',')
                      .Append(s.OpticDrawMs.ToString("F4", ic)).Append(',')
                      .Append(s.OtherCamsMs.ToString("F4", ic)).Append(',')
                      .Append(s.StageEarlyMs.ToString("F4", ic)).Append(',')
                      .Append(s.StageFixedMs.ToString("F4", ic)).Append(',')
                      .Append(s.StageUpdateMs.ToString("F4", ic)).Append(',')
                      .Append(s.StagePreLateMs.ToString("F4", ic)).Append(',')
                      .Append(s.StagePostLateMs.ToString("F4", ic)).Append(',')
                      .Append(s.GcGen0Delta).Append(',')
                      .Append(s.MonoHeapMb.ToString("F2", ic)).Append(',')
                      .Append(s.GcModeEnabled).Append(',')
                      .Append(s.IsScoped).Append(',')
                      .Append(s.CamTurnDeg.ToString("F4", ic)).Append(',')
                      .Append(s.PosX.ToString("F3", ic)).Append(',')
                      .Append(s.PosY.ToString("F3", ic)).Append(',')
                      .Append(s.PosZ.ToString("F3", ic)).Append(',')
                      .Append(s.Yaw.ToString("F2", ic)).Append(',')
                      .Append(s.Pitch.ToString("F2", ic)).Append(',')
                      .Append(s.SunAltDeg.ToString("F2", ic)).Append(',')
                      .Append(s.Clouds.ToString("F4", ic)).Append(',')
                      .Append(s.Fog.ToString("F4", ic)).Append(',')
                      .Append(s.Rain.ToString("F4", ic)).Append(',')
                      .Append(s.SunIntensity.ToString("F4", ic)).Append(',')
                      .Append(s.SunShadowsMode).Append(',')
                      .Append(s.ShadowCascades).Append(',')
                      .Append(s.ShadowDist.ToString("F1", ic)).Append(',')
                      .Append(s.LodBias.ToString("F3", ic)).Append(',')
                      .Append(s.Indoor).Append(',')
                      .Append(s.BotsAlive).Append(',')
                      .Append(s.BotsActive).Append(',')
                      .Append(s.BotsCombat).Append(',')
                      .Append(s.BotsVisible).Append(',')
                      .Append(s.BotsWithin30m).Append(',')
                      .Append(s.BotsWithin80m).Append(',')
                      .Append(s.BotsLoading).Append(',')
                      .Append(s.BotsDelayed).Append(',')
                      .Append(s.RagdollsActive).Append(',')
                      .Append(s.AnimatorsActive).Append(',')
                      .Append(s.SmoothieLodSkipped).Append(',')
                      .Append(s.DistantShadowRemaining).Append(',')
                      .Append(s.RenderThreadMs.ToString("F4", ic)).Append(',')
                      .Append(s.StagePresentWaitMs.ToString("F4", ic)).Append(',')
                      .Append(s.VramLocalMb.ToString("F1", ic)).Append(',')
                      .Append(s.VramNonlocalMb.ToString("F1", ic)).Append(',')
                      .Append(s.VramBudgetMb.ToString("F1", ic)).Append(',')
                      .Append(s.GpuUtilPct).Append(',')
                      .Append(s.GpuClockMhz).Append(',')
                      .Append(s.GpuTempC).Append(',')
                      .Append(s.GpuThrottleMask).Append(',')
                      .Append(s.PhysicsBodies).Append(',')
                      .Append(s.PhysicsSimActive).Append(',')
                      .Append(s.BotsDormant).Append(',')
                      .Append(s.FirstChanceExcRate);
                    sw.WriteLine(sb.ToString());
                }
            }
            ReplaceFileAtomic(tmpPath, path);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    internal static string SanitizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "default";
        var sb = new StringBuilder(Math.Min(value.Length, 64));
        foreach (char c in value)
        {
            if (sb.Length >= 64) break;
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
            else if (c == ' ' || c == '.' || c == '/') sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }
}
