using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using OdtTelemetry.Domains;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Core;

internal sealed class MutationSpec
{
    [JsonPropertyName("target")] public string Target { get; set; }
    [JsonPropertyName("value")] public JsonNode Value { get; set; }
}

internal sealed class BenchPhaseSpec
{
    [JsonPropertyName("name")] public string Name { get; set; }
    [JsonPropertyName("baseline")] public bool Baseline { get; set; }
    [JsonPropertyName("settle_sec")] public float? SettleSec { get; set; }
    [JsonPropertyName("measure_sec")] public float? MeasureSec { get; set; }
    [JsonPropertyName("mutations")] public List<MutationSpec> Mutations { get; set; } = new();
}

internal sealed class CameraPanSpec
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("yaw_deg")] public float YawDeg { get; set; } = 30.0f;
    [JsonPropertyName("pitch_deg")] public float PitchDeg { get; set; }
    [JsonPropertyName("ping_pong")] public bool PingPong { get; set; } = true;
}

internal sealed class ExperimentSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "bench";
    [JsonPropertyName("settle_sec")] public float SettleSec { get; set; } = 0.6f;
    [JsonPropertyName("measure_sec")] public float MeasureSec { get; set; } = 2.0f;
    [JsonPropertyName("interleave_baselines")] public bool InterleaveBaselines { get; set; } = true;
    [JsonPropertyName("freeze_cam")] public bool FreezeCam { get; set; } = true;
    [JsonPropertyName("camera_pan")] public CameraPanSpec CameraPan { get; set; }
    [JsonPropertyName("capture_screenshots")] public bool CaptureScreenshots { get; set; }
    [JsonPropertyName("lock_weather")] public bool LockWeather { get; set; }
    [JsonPropertyName("weather")] public JsonObject Weather { get; set; }
    [JsonPropertyName("enable_player_loop")] public bool EnablePlayerLoop { get; set; } = true;
    [JsonPropertyName("wait_distant_shadow_idle")] public bool WaitDistantShadowIdle { get; set; }
    [JsonPropertyName("phases")] public List<BenchPhaseSpec> Phases { get; set; } = new();
}

internal sealed class ExecutedPhaseRecord
{
    public int Index { get; set; }
    public string Name { get; set; }
    public bool IsBaseline { get; set; }
    public float SettleSec { get; set; }
    public float MeasureSec { get; set; }
    public long SettleStartQpc { get; set; }
    public long MeasureStartQpc { get; set; }
    public long MeasureEndQpc { get; set; }
    public List<MutationSpec> Mutations { get; set; } = new();
}

// Declarative JSON bracketed interleaved A/B benchmark runner.
// Expands non-baseline phases into Base_0 -> T0 -> Base_1 -> T1 -> ... -> Base_K,
// applies arbitrary registered mutators cleanly, emits ETW phase markers, and guarantees
// full restoration on finish, abort, or plugin unload.
internal sealed class BenchRunner
{
    private readonly TelemetryRegistry _registry;
    private readonly RingRecorder _recorder;
    private readonly SurgicalProbeRunner _probes;
    private readonly Func<bool> _isAllocRunning;

    private bool _running;
    private volatile bool _writing;
    private volatile Task _writeTask;
    private ExperimentSpec _spec;
    private List<BenchPhaseSpec> _expanded;
    private List<ExecutedPhaseRecord> _executed;
    private CaptureHandle _capture;
    private string _lastCaptureId;
    private string _lastCaptureDir;
    private int _phaseCursor;
    private bool _inSettle;
    private bool _waitingDistantShadow;
    private float _distantShadowWaitDeadline;
    private float _phaseEndsAt;
    private string _lastAbortReason;
    private bool _startedInRaid;
    private string _startedMapId;
    private string _startedSceneName;
    private volatile bool _sceneUnloadedAbortPending;
    private bool _sceneHooked;

    private readonly Stack<(IMutatorHandler Handler, string Target, object Saved)> _activeUndo = new();
    private bool _weFrozeCam;
    private bool _hasPanAnchor;
    private Vector2 _panAnchorRot;
    private float _phaseMeasureStartTime;
    private bool _phaseScreenshotTaken;
    private bool _weLockedWeather;
    private JsonObject _savedLockedWeatherValues;
    private bool _appliedInitialWeather;
    private bool _unityExplorerUiOpenObserved;
    private volatile object _lastResult;

    internal bool IsRunning => _running || _writing;
    internal object LastResult => _lastResult;
    internal Task CurrentWriteTask => _writeTask;

    internal BenchRunner(
        TelemetryRegistry registry,
        RingRecorder recorder,
        SurgicalProbeRunner probes = null,
        Func<bool> isAllocRunning = null)
    {
        _registry = registry;
        _recorder = recorder;
        _probes = probes;
        _isAllocRunning = isAllocRunning;
    }

    internal static List<BenchPhaseSpec> ExpandPhases(ExperimentSpec spec)
    {
        var expanded = new List<BenchPhaseSpec>();
        if (spec?.Phases == null || spec.Phases.Count == 0) return expanded;

        if (!spec.InterleaveBaselines)
        {
            expanded.AddRange(spec.Phases);
            return expanded;
        }

        int baseIdx = 0;
        var testPhases = spec.Phases.Where(p => !p.Baseline).ToList();
        if (testPhases.Count == 0)
        {
            expanded.AddRange(spec.Phases);
            return expanded;
        }

        var firstExplicitBaseline = spec.Phases.FirstOrDefault(p => p.Baseline);
        var baselineMutations = firstExplicitBaseline?.Mutations != null && firstExplicitBaseline.Mutations.Count > 0
            ? firstExplicitBaseline.Mutations
            : null;
        float? baselineSettle = firstExplicitBaseline?.SettleSec;
        float? baselineMeasure = firstExplicitBaseline?.MeasureSec;

        BenchPhaseSpec MakeBaselinePhase() => new()
        {
            Name = $"Base_{baseIdx++}",
            Baseline = true,
            SettleSec = baselineSettle,
            MeasureSec = baselineMeasure,
            Mutations = baselineMutations != null
                ? new List<MutationSpec>(baselineMutations)
                : new List<MutationSpec>()
        };

        expanded.Add(MakeBaselinePhase());
        foreach (var tp in testPhases)
        {
            expanded.Add(tp);
            expanded.Add(MakeBaselinePhase());
        }
        return expanded;
    }

    internal object Start(ExperimentSpec spec, string capturesRoot, string tagOverride = null)
    {
        if (_running || _writing) throw new InvalidOperationException("A benchmark is already running or finalizing.");
        if (_probes != null && _probes.IsRunning) throw new InvalidOperationException("Cannot start a benchmark while a surgical probe is running.");
        if (_isAllocRunning != null && _isAllocRunning()) throw new InvalidOperationException("Cannot start a benchmark while an allocation profiler run is active.");
        if (_recorder.IsCapturing) throw new InvalidOperationException("Stop active capture before starting a benchmark.");
        if (spec == null || spec.Phases == null || spec.Phases.Count == 0)
            throw new ArgumentException("ExperimentSpec must include at least one phase.");

        ValidateFiniteTiming(spec.SettleSec, "settle_sec");
        ValidateFiniteTiming(spec.MeasureSec, "measure_sec");
        if (spec.CameraPan != null)
        {
            ValidateFiniteTiming(spec.CameraPan.YawDeg, "camera_pan.yaw_deg");
            ValidateFiniteTiming(spec.CameraPan.PitchDeg, "camera_pan.pitch_deg");
        }
        for (int i = 0; i < spec.Phases.Count; i++)
        {
            var p = spec.Phases[i];
            if (p == null) continue;
            if (p.SettleSec.HasValue) ValidateFiniteTiming(p.SettleSec.Value, $"phases[{i}].settle_sec");
            if (p.MeasureSec.HasValue) ValidateFiniteTiming(p.MeasureSec.Value, $"phases[{i}].measure_sec");
        }

        var expanded = ExpandPhases(spec);

        // Pre-validate every mutator target (including handler.Get) before touching any live setting or starting Base_0.
        var validatedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var phase in expanded)
        {
            if (phase.Mutations == null) continue;
            foreach (var mut in phase.Mutations)
            {
                if (string.IsNullOrWhiteSpace(mut.Target))
                {
                    throw new ArgumentException($"Empty mutator target in phase '{phase.Name}'.");
                }
                var handler = _registry.FindMutator(mut.Target);
                if (handler == null)
                {
                    throw new ArgumentException($"Unknown mutator target '{mut.Target}' in phase '{phase.Name}'.");
                }
                if (validatedTargets.Add(mut.Target))
                {
                    try
                    {
                        _ = handler.Get(mut.Target);
                    }
                    catch (Exception ex)
                    {
                        throw new ArgumentException($"Mutator pre-validation failed for '{mut.Target}' in phase '{phase.Name}': {ex.Message}", ex);
                    }
                }
            }
        }

        _spec = spec;
        _expanded = expanded;
        _executed = new List<ExecutedPhaseRecord>(_expanded.Count);
        _lastAbortReason = null;

        string captureTag = !string.IsNullOrWhiteSpace(tagOverride)
            ? tagOverride.Trim()
            : $"bench_{spec.Name}";
        _capture = _recorder.StartCapture(capturesRoot, captureTag, spec.EnablePlayerLoop);
        try
        {
            _lastCaptureId = _capture.Id;
            _lastCaptureDir = _capture.Directory;
            _running = true;
            _phaseCursor = -1;
            _startedInRaid = _recorder.LatestScalars.InRaid;
            _startedMapId = _recorder.LatestScalars.MapId;
            _startedSceneName = SceneManager.GetActiveScene().name;
            _sceneUnloadedAbortPending = false;
            _unityExplorerUiOpenObserved = UnityExplorerBridgeDomain.IsUiMenuOpen();
            if (_unityExplorerUiOpenObserved)
            {
                EventBus.Emit("unity_explorer_ui_open", "bench", new { phase = -1, at = "start" });
            }
            HookSceneUnloaded(true);
            bool isHeadless = Il2CppSymbolResolver.IsHeadlessRuntime();
            _weFrozeCam = false;
            _hasPanAnchor = false;
            if (!isHeadless && spec.CameraPan != null && spec.CameraPan.Enabled)
            {
                try
                {
                    var gw = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;
                    var mp = gw?.MainPlayer;
                    if (mp != null)
                    {
                        _panAnchorRot = mp.Rotation;
                        _hasPanAnchor = true;
                    }
                }
                catch { }
            }
            if (!isHeadless && spec.FreezeCam && _registry.TryGetAction("raid", "freeze_cam", out var freezeAct))
            {
                try
                {
                    object res = freezeAct(new JsonObject { ["enabled"] = true });
                    bool? wasEnabled = ReadReturnedBool(res, "was_enabled");
                    bool? isEnabled = ReadReturnedBool(res, "enabled");
                    _weFrozeCam = (isEnabled ?? true) && !(wasEnabled ?? false);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench freeze_cam failed: {ex.Message}");
                }
            }

            _weLockedWeather = false;
            _savedLockedWeatherValues = null;
            _appliedInitialWeather = false;
            bool hasExplicitWeather = spec.Weather.HasValues();
            bool wantWeatherControl = spec.LockWeather || hasExplicitWeather;
            if (wantWeatherControl && _registry.TryGetAction("weather", "lock", out var lockWeatherAct))
            {
                object lockRes = null;
                try
                {
                    lockRes = lockWeatherAct(new JsonObject { ["locked"] = true });
                    bool? wasLocked = ReadReturnedBool(lockRes, "was_locked");
                    bool? isLocked = ReadReturnedBool(lockRes, "locked");
                    _weLockedWeather = (isLocked ?? true) && !(wasLocked ?? false);
                }
                catch (Exception ex)
                {
                    if (hasExplicitWeather) throw;
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench weather lock failed: {ex.Message}");
                }

                if (hasExplicitWeather)
                {
                    if (!_weLockedWeather && lockRes != null)
                    {
                        // User already had weather locked before bench; snapshot current locked values to restore on Finish.
                        _savedLockedWeatherValues = SnapshotReturnedWeather(lockRes, spec.Weather);
                    }
                    if (!_registry.TryGetAction("weather", "set", out var setWeatherAct))
                    {
                        throw new InvalidOperationException("Benchmark requested weather preset, but 'weather/set' action is unavailable.");
                    }
                    // Do not swallow weather/set failures: allow rollback via outer catch.
                    setWeatherAct(spec.Weather);
                    _appliedInitialWeather = true;
                }
            }
            else if (hasExplicitWeather)
            {
                if (!_registry.TryGetAction("weather", "set", out var setWeatherAct))
                {
                    throw new InvalidOperationException("Benchmark requested weather preset, but 'weather/set' action is unavailable.");
                }
                setWeatherAct(spec.Weather);
                _appliedInitialWeather = true;
            }

            if (spec.WaitDistantShadowIdle && _recorder.LatestScalars.DistantShadowRemaining > 0)
            {
                _waitingDistantShadow = true;
                _distantShadowWaitDeadline = Time.realtimeSinceStartup + 5.0f;
                _recorder.SetPhase(-1, isSettle: true);
                HudBanner.SetPersistent("bench", $"BENCH {_spec.Name} [WAITING DistantShadow]");
            }
            else
            {
                _waitingDistantShadow = false;
                AdvancePhase();
            }

            if (!_running)
            {
                throw new InvalidOperationException($"Benchmark aborted on initial phase: {_lastAbortReason ?? "unknown"}");
            }

            double estSec = 0.0;
            for (int i = 0; i < _expanded.Count; i++)
            {
                estSec += ResolvePhaseSettleSec(_expanded[i], i) + ResolvePhaseMeasureSec(_expanded[i]);
            }

            return new
            {
                status = "running",
                capture_id = _capture.Id,
                capture_dir = _capture.Directory,
                total_phases = _expanded.Count,
                estimated_sec = Math.Round(estSec, 1)
            };
        }
        catch (Exception ex)
        {
            if (_running)
            {
                try { Finish(aborted: true, reason: $"start_error:{ex.Message}"); } catch { }
            }
            throw;
        }
    }

    internal object StartFromPresetFile(string presetPath, string capturesRoot, string tagOverride = null)
    {
        if (!File.Exists(presetPath))
        {
            throw new FileNotFoundException($"Benchmark preset not found: {presetPath}");
        }
        string json = File.ReadAllText(presetPath, Encoding.UTF8);
        var spec = TelemetryJson.Deserialize<ExperimentSpec>(json)
            ?? throw new InvalidOperationException($"Failed to parse preset JSON: {presetPath}");
        return Start(spec, capturesRoot, tagOverride);
    }

    internal void Tick()
    {
        if (!_running) return;
        try
        {
            if (_sceneUnloadedAbortPending || (_startedInRaid && !_recorder.LatestScalars.InRaid))
            {
                Abort("raid_ended");
                return;
            }

            float now = Time.realtimeSinceStartup;

            if (_waitingDistantShadow)
            {
                int rem = _recorder.LatestScalars.DistantShadowRemaining;
                if (rem <= 0 || now >= _distantShadowWaitDeadline)
                {
                    _waitingDistantShadow = false;
                    AdvancePhase();
                }
                return;
            }

            if (now < _phaseEndsAt)
            {
                if (!_inSettle)
                {
                    if (!_unityExplorerUiOpenObserved && UnityExplorerBridgeDomain.IsUiMenuOpen())
                    {
                        _unityExplorerUiOpenObserved = true;
                        EventBus.Emit("unity_explorer_ui_open", "bench", new { phase = _phaseCursor, at = "measure" });
                    }
                    ApplyDeterministicCameraPan(now);
                }
                return;
            }

            if (_inSettle)
            {
                // Capture phase screenshot at end of settle (while IsSettle is still true) so PNG
                // readback/encoding never pollutes measured frames.
                CapturePhaseScreenshotNow();

                // Transition settle -> measure
                _inSettle = false;
                _phaseMeasureStartTime = now;
                var rec = _executed[_phaseCursor];
                rec.MeasureStartQpc = QpcClock.Now();
                _recorder.SetPhase(_phaseCursor, isSettle: false);
                EtwEmitter.Emit("PhaseMeasureStart", rec.Name, _phaseCursor, isSettle: false);
                EventBus.Emit("bench_phase_measure", "bench", new { index = _phaseCursor, name = rec.Name });
                _phaseEndsAt = now + Math.Max(0.1f, rec.MeasureSec);
                HudBanner.SetPersistent("bench", $"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {rec.Name} (MEAS)");
            }
            else
            {
                // Finish current phase and move to next
                _executed[_phaseCursor].MeasureEndQpc = QpcClock.Now();
                EtwEmitter.Emit("PhaseEnd", _executed[_phaseCursor].Name, _phaseCursor, isSettle: false);
                RestoreActiveMutations();

                if (_phaseCursor + 1 >= _expanded.Count)
                {
                    Finish(aborted: false, reason: null);
                }
                else
                {
                    AdvancePhase();
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] BenchRunner.Tick error: {ex}");
            if (_running)
            {
                try { Finish(aborted: true, reason: $"tick_error:{ex.Message}"); } catch { }
            }
        }
    }

    internal object Abort(string reason = "user_abort")
    {
        if (!_running)
        {
            return new { status = _writing ? "finalizing" : "idle", writing = _writing, last_result = _lastResult };
        }
        if (!_inSettle && _phaseCursor >= 0 && _phaseCursor < _executed.Count && _executed[_phaseCursor].MeasureEndQpc == 0)
        {
            _executed[_phaseCursor].MeasureEndQpc = QpcClock.Now();
        }
        return Finish(aborted: true, reason: reason);
    }

    internal object GetStatus()
    {
        if (!_running && !_writing)
        {
            return new { running = false, writing = false, last_result = _lastResult };
        }

        if (!_running && _writing)
        {
            return new
            {
                running = true,
                writing = true,
                experiment = _spec?.Name,
                capture_id = _lastCaptureId,
                capture_dir = _lastCaptureDir,
                phase_index = _phaseCursor,
                total_phases = _expanded?.Count ?? 0,
                phase_name = "finalizing",
                in_settle = false,
                remaining_phase_sec = 0f
            };
        }

        var current = _phaseCursor >= 0 && _phaseCursor < _expanded.Count ? _expanded[_phaseCursor] : null;
        return new
        {
            running = true,
            writing = false,
            experiment = _spec?.Name,
            capture_id = _capture?.Id,
            capture_dir = _capture?.Directory,
            phase_index = _phaseCursor,
            total_phases = _expanded?.Count ?? 0,
            phase_name = current?.Name,
            in_settle = _inSettle,
            remaining_phase_sec = Math.Max(0f, _phaseEndsAt - Time.realtimeSinceStartup)
        };
    }

    internal void Shutdown()
    {
        HookSceneUnloaded(false);
        if (_running)
        {
            if (!_inSettle && _phaseCursor >= 0 && _phaseCursor < _executed.Count && _executed[_phaseCursor].MeasureEndQpc == 0)
            {
                _executed[_phaseCursor].MeasureEndQpc = QpcClock.Now();
            }
            try { Finish(aborted: true, reason: "shutdown", synchronousWrite: true); } catch { }
        }
        else if (_writeTask != null)
        {
            try { _writeTask.Wait(3000); } catch { }
        }
    }

    private void HookSceneUnloaded(bool on)
    {
        if (on == _sceneHooked) return;
        if (on)
        {
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            _sceneHooked = true;
        }
        else
        {
            try { SceneManager.sceneUnloaded -= OnSceneUnloaded; } catch { }
            _sceneHooked = false;
        }
    }

    private void OnSceneUnloaded(Scene scene)
    {
        if (!_running || string.IsNullOrEmpty(scene.name)) return;
        if ((!string.IsNullOrEmpty(_startedSceneName) &&
             string.Equals(scene.name, _startedSceneName, StringComparison.OrdinalIgnoreCase)) ||
            (_startedInRaid && !string.IsNullOrEmpty(_startedMapId) &&
             scene.name.IndexOf(_startedMapId, StringComparison.OrdinalIgnoreCase) >= 0))
        {
            _sceneUnloadedAbortPending = true;
        }
    }

    private void AdvancePhase()
    {
        _phaseCursor++;
        var phase = _expanded[_phaseCursor];

        try
        {
            ApplyMutations(phase.Mutations);
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] Bench mutation failed on phase '{phase.Name}': {ex}");
            Finish(aborted: true, reason: $"mutation_error:{ex.Message}");
            return;
        }

        float phaseSettle = ResolvePhaseSettleSec(phase, _phaseCursor);
        float phaseMeasure = ResolvePhaseMeasureSec(phase);

        long qpc = QpcClock.Now();
        _executed.Add(new ExecutedPhaseRecord
        {
            Index = _phaseCursor,
            Name = phase.Name,
            IsBaseline = phase.Baseline,
            SettleSec = phaseSettle,
            MeasureSec = phaseMeasure,
            SettleStartQpc = qpc,
            Mutations = phase.Mutations ?? new List<MutationSpec>()
        });

        _inSettle = phaseSettle > 0.01f;
        _recorder.SetPhase(_phaseCursor, isSettle: _inSettle);
        EtwEmitter.Emit(_inSettle ? "PhaseSettleStart" : "PhaseMeasureStart", phase.Name, _phaseCursor, isSettle: _inSettle);
        EventBus.Emit("bench_phase_start", "bench", new
        {
            index = _phaseCursor,
            name = phase.Name,
            baseline = phase.Baseline,
            settle = _inSettle,
            settle_sec = phaseSettle,
            measure_sec = phaseMeasure
        });

        _phaseScreenshotTaken = false;
        if (!_inSettle)
        {
            CapturePhaseScreenshotNow();
            _executed[_phaseCursor].MeasureStartQpc = qpc;
            _phaseMeasureStartTime = Time.realtimeSinceStartup;
            _phaseEndsAt = _phaseMeasureStartTime + Math.Max(0.1f, phaseMeasure);
            HudBanner.SetPersistent("bench", $"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {phase.Name} (MEAS)");
        }
        else
        {
            // Reset pan back to anchor during settle so every phase starts from the exact same view
            RestorePanAnchorOnly();
            _phaseEndsAt = Time.realtimeSinceStartup + phaseSettle;
            HudBanner.SetPersistent("bench", $"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {phase.Name} (SETTLE)");
        }
    }

    private void ApplyDeterministicCameraPan(float now)
    {
        if (!_hasPanAnchor || _spec?.CameraPan == null || !_spec.CameraPan.Enabled) return;
        try
        {
            var gw = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;
            var mp = gw?.MainPlayer;
            if (mp == null) return;
            float dur = Math.Max(0.1f, _executed[_phaseCursor].MeasureSec);
            float t = Mathf.Clamp01((now - _phaseMeasureStartTime) / dur);
            float wave = _spec.CameraPan.PingPong ? Mathf.Sin(t * Mathf.PI) : t;
            float yaw = _panAnchorRot.x + _spec.CameraPan.YawDeg * wave;
            float pitch = Mathf.Clamp(_panAnchorRot.y + _spec.CameraPan.PitchDeg * wave, -85f, 85f);
            mp.Rotation = new Vector2(yaw, pitch);
        }
        catch { }
    }

    private void RestorePanAnchorOnly()
    {
        if (!_hasPanAnchor) return;
        try
        {
            var gw = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated ? Comfort.Common.Singleton<EFT.GameWorld>.Instance : null;
            var mp = gw?.MainPlayer;
            if (mp != null) mp.Rotation = _panAnchorRot;
        }
        catch { }
    }

    private void CapturePhaseScreenshotNow()
    {
        if (_phaseScreenshotTaken || _spec == null || !_spec.CaptureScreenshots || _capture == null) return;
        if (Il2CppSymbolResolver.IsHeadlessRuntime()) return;
        _phaseScreenshotTaken = true;
        try
        {
            string shotsDir = Path.Combine(_capture.Directory, "screenshots");
            Directory.CreateDirectory(shotsDir);
            string safeName = new string((_executed[_phaseCursor].Name ?? "phase").Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());
            string pngPath = Path.Combine(shotsDir, $"phase_{_phaseCursor:D2}_{safeName}.png");
            ScreenCapture.CaptureScreenshot(pngPath, 1);
            EventBus.Emit("bench_screenshot", "bench", new { phase = _phaseCursor, name = _executed[_phaseCursor].Name, path = pngPath });
        }
        catch { }
    }

    private void ApplyMutations(List<MutationSpec> mutations)
    {
        if (mutations == null || mutations.Count == 0) return;
        foreach (var m in mutations)
        {
            var handler = _registry.FindMutator(m.Target)
                ?? throw new InvalidOperationException($"Mutator not found: {m.Target}");
            object saved = handler.Get(m.Target);
            _activeUndo.Push((handler, m.Target, saved));
            handler.Set(m.Target, m.Value);
        }
    }

    private void RestoreActiveMutations()
    {
        while (_activeUndo.Count > 0)
        {
            var (handler, target, saved) = _activeUndo.Pop();
            try
            {
                handler.Restore(target, saved);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to restore mutator '{target}': {ex.Message}");
            }
        }
    }

    private object Finish(bool aborted, string reason, bool synchronousWrite = false)
    {
        _running = false;
        _waitingDistantShadow = false;
        _sceneUnloadedAbortPending = false;
        HookSceneUnloaded(false);
        _lastAbortReason = aborted ? reason : null;
        RestoreActiveMutations();

        if (_weLockedWeather && _registry.TryGetAction("weather", "lock", out var lockWeatherAct))
        {
            try { lockWeatherAct(new JsonObject { ["locked"] = false }); } catch { }
            _weLockedWeather = false;
        }
        else if (_savedLockedWeatherValues != null && _registry.TryGetAction("weather", "set", out var restoreWeatherAct))
        {
            try { restoreWeatherAct(_savedLockedWeatherValues); } catch { }
            _savedLockedWeatherValues = null;
        }
        _appliedInitialWeather = false;

        RestorePanAnchorOnly();
        _hasPanAnchor = false;

        if (_weFrozeCam && _registry.TryGetAction("raid", "freeze_cam", out var freezeAct))
        {
            try { freezeAct(new JsonObject { ["enabled"] = false }); } catch { }
            _weFrozeCam = false;
        }

        CaptureHandle cap = null;
        FrameSample[] snapshot = null;
        try
        {
            if (_recorder.IsCapturing)
            {
                cap = _recorder.StopCaptureSnapshot(out snapshot);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench StopCapture error: {ex.Message}");
        }
        _capture = null;

        var specSnap = _spec;
        var executedSnap = _executed != null
            ? new List<ExecutedPhaseRecord>(_executed)
            : new List<ExecutedPhaseRecord>();
        int phasesCompleted = executedSnap.Count(p => p.MeasureEndQpc > 0);
        int frameCount = snapshot?.Length ?? cap?.FrameCount ?? 0;
        bool ueUiOpenSnap = _unityExplorerUiOpenObserved;

        object resultObj = new
        {
            status = aborted ? "aborted" : "completed",
            reason,
            experiment = specSnap?.Name,
            capture_id = cap?.Id,
            capture_dir = cap?.Directory,
            frames = frameCount,
            phases_completed = phasesCompleted,
            unity_explorer_ui_open = ueUiOpenSnap
        };

        void WriteOutputsAtomic()
        {
            if (cap == null) return;

            try
            {
                RingRecorder.WriteFramesCsv(cap.FramesCsvPath, snapshot ?? Array.Empty<FrameSample>());
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] Failed writing bench frames.csv: {ex.Message}");
            }

            string tmpPath = null;
            try
            {
                string phasesPath = Path.Combine(cap.Directory, "phases.json");
                tmpPath = phasesPath + ".tmp";
                string json = TelemetryJson.SerializeIndented(new
                {
                    experiment = specSnap,
                    aborted,
                    abort_reason = reason,
                    unity_explorer_ui_open = ueUiOpenSnap,
                    phases = executedSnap
                });
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                RingRecorder.ReplaceFileAtomic(tmpPath, phasesPath);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(tmpPath))
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing phases.json: {ex.Message}");
            }
        }

        if (synchronousWrite)
        {
            WriteOutputsAtomic();
            _lastResult = resultObj;
            _writing = false;
            _writeTask = null;
        }
        else
        {
            _writing = true;
            _writeTask = Task.Run(() =>
            {
                try
                {
                    WriteOutputsAtomic();
                }
                finally
                {
                    _lastResult = resultObj;
                    _writing = false;
                }
            });
        }

        HudBanner.SetPersistent("bench", null);
        HudBanner.Flash(aborted ? $"Bench ABORTED ({reason})" : $"Bench DONE: {specSnap?.Name} ({frameCount} frames)", 4.0f);
        return resultObj;
    }

    private static void ValidateFiniteTiming(float value, string fieldName)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw new ArgumentException($"Benchmark timing '{fieldName}' must be a finite number.");
        }
    }

    private float ResolvePhaseSettleSec(BenchPhaseSpec phase, int cursor)
    {
        float raw = phase?.SettleSec ?? _spec?.SettleSec ?? 0.6f;
        float val = (float.IsNaN(raw) || float.IsInfinity(raw))
            ? 0.6f
            : Math.Clamp(raw, 0f, 60f);
        // When spec.Weather changed clouds/time before Phase 0, give TOD_Sky >= 1.3 s to settle on Low shadows.
        if (cursor == 0 && _appliedInitialWeather && val < 1.3f)
        {
            val = 1.3f;
        }
        return val;
    }

    private float ResolvePhaseMeasureSec(BenchPhaseSpec phase)
    {
        float raw = phase?.MeasureSec ?? _spec?.MeasureSec ?? 2.0f;
        return (float.IsNaN(raw) || float.IsInfinity(raw))
            ? 2.0f
            : Math.Clamp(raw, 0.1f, 300f);
    }

    private static JsonObject SnapshotReturnedWeather(object lockResult, JsonObject requestedWeather)
    {
        if (lockResult == null || requestedWeather == null) return null;
        var restore = new JsonObject(TelemetryJson.NodeOptions);
        foreach (string key in new[] { "cloud_density", "fog", "rain", "wind_magnitude", "hour" })
        {
            if (requestedWeather[key] == null) continue;
            float? prev = ReadReturnedFloat(lockResult, key);
            if (prev.HasValue)
            {
                restore[key] = prev.Value;
            }
        }
        return restore.HasValues() ? restore : null;
    }

    private static float? ReadReturnedFloat(object obj, string propName)
    {
        if (obj == null) return null;
        if (obj is JsonObject jo) return jo.GetFloat(propName);
        var prop = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (prop != null && prop.GetIndexParameters().Length == 0)
        {
            object val = prop.GetValue(obj);
            if (val is float f) return f;
            if (val is double d) return (float)d;
            if (val is int i) return i;
        }
        return null;
    }

    private static bool? ReadReturnedBool(object obj, string propName)
    {
        if (obj == null) return null;
        if (obj is JsonObject jo) return jo.GetBool(propName);
        var prop = obj.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        if (prop != null && prop.GetIndexParameters().Length == 0 && prop.GetValue(obj) is bool b)
        {
            return b;
        }
        return null;
    }
}
