using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OdtTelemetry.Core;

internal sealed class MutationSpec
{
    [JsonProperty("target")] public string Target { get; set; }
    [JsonProperty("value")] public JToken Value { get; set; }
}

internal sealed class BenchPhaseSpec
{
    [JsonProperty("name")] public string Name { get; set; }
    [JsonProperty("baseline")] public bool Baseline { get; set; }
    [JsonProperty("mutations")] public List<MutationSpec> Mutations { get; set; } = new();
}

internal sealed class ExperimentSpec
{
    [JsonProperty("name")] public string Name { get; set; } = "bench";
    [JsonProperty("settle_sec")] public float SettleSec { get; set; } = 0.6f;
    [JsonProperty("measure_sec")] public float MeasureSec { get; set; } = 2.0f;
    [JsonProperty("interleave_baselines")] public bool InterleaveBaselines { get; set; } = true;
    [JsonProperty("freeze_cam")] public bool FreezeCam { get; set; } = true;
    [JsonProperty("lock_weather")] public bool LockWeather { get; set; }
    [JsonProperty("enable_player_loop")] public bool EnablePlayerLoop { get; set; } = true;
    [JsonProperty("phases")] public List<BenchPhaseSpec> Phases { get; set; } = new();
}

internal sealed class ExecutedPhaseRecord
{
    public int Index { get; set; }
    public string Name { get; set; }
    public bool IsBaseline { get; set; }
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

    private bool _running;
    private ExperimentSpec _spec;
    private List<BenchPhaseSpec> _expanded;
    private List<ExecutedPhaseRecord> _executed;
    private CaptureHandle _capture;
    private int _phaseCursor;
    private bool _inSettle;
    private float _phaseEndsAt;

    private readonly Stack<(IMutatorHandler Handler, string Target, object Saved)> _activeUndo = new();
    private bool _weFrozeCam;
    private bool _weLockedWeather;
    private object _lastResult;

    internal bool IsRunning => _running;
    internal object LastResult => _lastResult;

    internal BenchRunner(TelemetryRegistry registry, RingRecorder recorder)
    {
        _registry = registry;
        _recorder = recorder;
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

        expanded.Add(new BenchPhaseSpec { Name = $"Base_{baseIdx++}", Baseline = true });
        foreach (var tp in testPhases)
        {
            expanded.Add(tp);
            expanded.Add(new BenchPhaseSpec { Name = $"Base_{baseIdx++}", Baseline = true });
        }
        return expanded;
    }

    internal object Start(ExperimentSpec spec, string capturesRoot)
    {
        if (_running) throw new InvalidOperationException("A benchmark is already running.");
        if (_recorder.IsCapturing) throw new InvalidOperationException("Stop active capture before starting a benchmark.");
        if (spec == null || spec.Phases == null || spec.Phases.Count == 0)
            throw new ArgumentException("ExperimentSpec must include at least one phase.");

        _spec = spec;
        _expanded = ExpandPhases(spec);
        _executed = new List<ExecutedPhaseRecord>(_expanded.Count);

        // Validate all mutator targets up-front before touching any live setting.
        foreach (var phase in _expanded)
        {
            if (phase.Mutations == null) continue;
            foreach (var mut in phase.Mutations)
            {
                if (string.IsNullOrWhiteSpace(mut.Target) || _registry.FindMutator(mut.Target) == null)
                {
                    throw new ArgumentException($"Unknown mutator target '{mut.Target}' in phase '{phase.Name}'.");
                }
            }
        }

        _capture = _recorder.StartCapture(capturesRoot, $"bench_{spec.Name}", spec.EnablePlayerLoop);
        _running = true;
        _phaseCursor = -1;

        if (spec.FreezeCam && _registry.TryGetAction("raid", "freeze_cam", out var freezeAct))
        {
            try
            {
                freezeAct(new JObject { ["enabled"] = true });
                _weFrozeCam = true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench freeze_cam failed: {ex.Message}");
            }
        }

        if (spec.LockWeather && _registry.TryGetAction("weather", "lock", out var lockWeatherAct))
        {
            try
            {
                lockWeatherAct(new JObject { ["locked"] = true });
                _weLockedWeather = true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench lock_weather failed: {ex.Message}");
            }
        }

        AdvancePhase();

        return new
        {
            status = "running",
            capture_id = _capture.Id,
            capture_dir = _capture.Directory,
            total_phases = _expanded.Count,
            estimated_sec = Math.Round(_expanded.Count * (spec.SettleSec + spec.MeasureSec), 1)
        };
    }

    internal object StartFromPresetFile(string presetPath, string capturesRoot)
    {
        if (!File.Exists(presetPath))
        {
            throw new FileNotFoundException($"Benchmark preset not found: {presetPath}");
        }
        string json = File.ReadAllText(presetPath, Encoding.UTF8);
        var spec = JsonConvert.DeserializeObject<ExperimentSpec>(json)
            ?? throw new InvalidOperationException($"Failed to parse preset JSON: {presetPath}");
        return Start(spec, capturesRoot);
    }

    internal void Tick()
    {
        if (!_running) return;
        float now = Time.realtimeSinceStartup;
        if (now < _phaseEndsAt) return;

        if (_inSettle)
        {
            // Transition settle -> measure
            _inSettle = false;
            var rec = _executed[_phaseCursor];
            rec.MeasureStartQpc = Stopwatch.GetTimestamp();
            _recorder.SetPhase(_phaseCursor, isSettle: false);
            EtwEmitter.Emit("PhaseMeasureStart", rec.Name, _phaseCursor, isSettle: false);
            EventBus.Emit("bench_phase_measure", "bench", new { index = _phaseCursor, name = rec.Name });
            _phaseEndsAt = now + Math.Max(0.1f, _spec.MeasureSec);
            HudBanner.SetPersistent($"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {rec.Name} (MEAS)");
        }
        else
        {
            // Finish current phase and move to next
            _executed[_phaseCursor].MeasureEndQpc = Stopwatch.GetTimestamp();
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

    internal object Abort(string reason = "user_abort")
    {
        if (!_running) return new { status = "idle" };
        Finish(aborted: true, reason: reason);
        return _lastResult;
    }

    internal object GetStatus()
    {
        if (!_running)
        {
            return new { running = false, last_result = _lastResult };
        }

        var current = _phaseCursor >= 0 && _phaseCursor < _expanded.Count ? _expanded[_phaseCursor] : null;
        return new
        {
            running = true,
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
        if (_running)
        {
            try { Finish(aborted: true, reason: "shutdown"); } catch { }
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

        long qpc = Stopwatch.GetTimestamp();
        _executed.Add(new ExecutedPhaseRecord
        {
            Index = _phaseCursor,
            Name = phase.Name,
            IsBaseline = phase.Baseline,
            SettleStartQpc = qpc,
            Mutations = phase.Mutations ?? new List<MutationSpec>()
        });

        _inSettle = _spec.SettleSec > 0.01f;
        _recorder.SetPhase(_phaseCursor, isSettle: _inSettle);
        EtwEmitter.Emit(_inSettle ? "PhaseSettleStart" : "PhaseMeasureStart", phase.Name, _phaseCursor, isSettle: _inSettle);
        EventBus.Emit("bench_phase_start", "bench", new
        {
            index = _phaseCursor,
            name = phase.Name,
            baseline = phase.Baseline,
            settle = _inSettle
        });

        if (!_inSettle)
        {
            _executed[_phaseCursor].MeasureStartQpc = qpc;
            _phaseEndsAt = Time.realtimeSinceStartup + Math.Max(0.1f, _spec.MeasureSec);
            HudBanner.SetPersistent($"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {phase.Name} (MEAS)");
        }
        else
        {
            _phaseEndsAt = Time.realtimeSinceStartup + _spec.SettleSec;
            HudBanner.SetPersistent($"BENCH {_spec.Name} [{_phaseCursor + 1}/{_expanded.Count}] {phase.Name} (SETTLE)");
        }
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

    private void Finish(bool aborted, string reason)
    {
        _running = false;
        RestoreActiveMutations();

        if (_weLockedWeather && _registry.TryGetAction("weather", "lock", out var lockWeatherAct))
        {
            try { lockWeatherAct(new JObject { ["locked"] = false }); } catch { }
            _weLockedWeather = false;
        }

        if (_weFrozeCam && _registry.TryGetAction("raid", "freeze_cam", out var freezeAct))
        {
            try { freezeAct(new JObject { ["enabled"] = false }); } catch { }
            _weFrozeCam = false;
        }

        CaptureHandle cap = null;
        try
        {
            if (_recorder.IsCapturing) cap = _recorder.StopCapture();
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Bench StopCapture error: {ex.Message}");
        }

        if (cap != null)
        {
            try
            {
                string phasesPath = Path.Combine(cap.Directory, "phases.json");
                File.WriteAllText(phasesPath, JsonConvert.SerializeObject(new
                {
                    experiment = _spec,
                    aborted,
                    abort_reason = reason,
                    phases = _executed
                }, Formatting.Indented), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing phases.json: {ex.Message}");
            }
        }

        _lastResult = new
        {
            status = aborted ? "aborted" : "completed",
            reason,
            experiment = _spec?.Name,
            capture_id = cap?.Id,
            capture_dir = cap?.Directory,
            frames = cap?.FrameCount ?? 0,
            phases_completed = _executed?.Count ?? 0
        };

        HudBanner.SetPersistent(null);
        HudBanner.Flash(aborted ? $"Bench ABORTED ({reason})" : $"Bench DONE: {_spec?.Name} ({cap?.FrameCount ?? 0} frames)", 4.0f);
    }
}
