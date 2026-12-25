using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace OdtTelemetry.Core;

// Loopback-only (127.0.0.1) HTTP/JSON control plane allowing the host CLI (`telem`)
// to inspect state, trigger snapshots/captures/benchmarks/probes, and resolve live Mono JIT
// symbols without ever Alt-Tabbing out of EFT.
internal sealed class LoopbackServer
{
    private const int MaxRequestBodyBytes = 4 * 1024 * 1024; // 4 MB
    private const int MaxConcurrentRequests = 12;
    private const int BodyReadTimeoutMs = 5000;
    private const int MaxJitResolveAddresses = 8192;
    private const int MaxEtwDetailLength = 1024;

    private sealed class UnsupportedMediaTypeException : Exception
    {
        public UnsupportedMediaTypeException(string message) : base(message) { }
    }

    private sealed class RemoteControlDisabledException : Exception
    {
        public RemoteControlDisabledException(string message) : base(message) { }
    }

    private sealed class RequestTimeoutException : Exception
    {
        public RequestTimeoutException(string message) : base(message) { }
    }

    internal const int DefaultListenPort = 7777;
    internal const int DefaultHeadlessListenPort = 7779;

    private readonly object _lifecycleLock = new();
    private readonly SemaphoreSlim _requestGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private int _port;
    private int _configuredBasePort;
    private readonly MainThreadQueue _mainThread;
    private readonly TelemetryRegistry _registry;
    private readonly RingRecorder _recorder;
    private readonly BenchRunner _bench;
    private readonly SurgicalProbeRunner _probes;
    private readonly AllocProfilerRunner _alloc;
    private readonly GpuProbeRunner _gpuProbe;
    private readonly NativeProbeRunner _nativeProbe;
    private readonly string _capturesRoot;
    private readonly Func<object> _statusProvider;
    private readonly Func<bool> _isRemoteControlEnabled;
    private readonly HangWatchdog _hangWatchdog;
    private readonly Func<List<OdtTelemetry.Shared.Contracts.SessionHeartbeatRow>> _heartbeatProvider;
    private readonly Func<OdtTelemetry.Shared.Contracts.SessionDeltaSummary> _sessionDeltaProvider;
    private readonly Func<string> _previousSessionNoteProvider;

    private HttpListener _listener;
    private CancellationTokenSource _cts;
    private Task _loopTask;

    internal int Port => Volatile.Read(ref _port);
    internal bool IsRunning
    {
        get
        {
            var listener = Volatile.Read(ref _listener);
            if (listener == null) return false;
            try
            {
                return listener.IsListening;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }
    private bool RemoteControlEnabled => _isRemoteControlEnabled == null || _isRemoteControlEnabled();

    internal LoopbackServer(
        int port,
        MainThreadQueue mainThread,
        TelemetryRegistry registry,
        RingRecorder recorder,
        BenchRunner bench,
        SurgicalProbeRunner probes,
        AllocProfilerRunner alloc,
        string capturesRoot,
        Func<object> statusProvider,
        Func<bool> isRemoteControlEnabled = null,
        HangWatchdog hangWatchdog = null,
        GpuProbeRunner gpuProbe = null,
        NativeProbeRunner nativeProbe = null,
        Func<List<OdtTelemetry.Shared.Contracts.SessionHeartbeatRow>> heartbeatProvider = null,
        Func<OdtTelemetry.Shared.Contracts.SessionDeltaSummary> sessionDeltaProvider = null,
        Func<string> previousSessionNoteProvider = null)
    {
        _port = port;
        _mainThread = mainThread;
        _registry = registry;
        _recorder = recorder;
        _bench = bench;
        _probes = probes;
        _alloc = alloc;
        _gpuProbe = gpuProbe;
        _nativeProbe = nativeProbe;
        _capturesRoot = capturesRoot;
        _statusProvider = statusProvider;
        _isRemoteControlEnabled = isRemoteControlEnabled;
        _hangWatchdog = hangWatchdog;
        _heartbeatProvider = heartbeatProvider;
        _sessionDeltaProvider = sessionDeltaProvider;
        _previousSessionNoteProvider = previousSessionNoteProvider;
    }

    internal void Start() => Start(Port);

    internal static int ResolveEffectiveStartPort(int configuredPort, bool isHeadless, int? cliOverride)
    {
        if (cliOverride.HasValue) return cliOverride.Value;
        if (isHeadless && configuredPort == DefaultListenPort) return DefaultHeadlessListenPort;
        return configuredPort;
    }

    internal static int? TryReadCliPortOverride()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? string.Empty;
                if (a.StartsWith("-telem-port=", StringComparison.OrdinalIgnoreCase)
                    || a.StartsWith("--telem-port=", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = a.IndexOf('=');
                    if (int.TryParse(a.Substring(eq + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int p)
                        && p >= 1024 && p <= 65535)
                        return p;
                }
                else if ((string.Equals(a, "-telem-port", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a, "--telem-port", StringComparison.OrdinalIgnoreCase))
                    && i + 1 < args.Length
                    && int.TryParse(args[i + 1]?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int p2)
                    && p2 >= 1024 && p2 <= 65535)
                {
                    return p2;
                }
            }
        }
        catch { }
        return null;
    }

    internal void Start(int port, int reservedHostWatchPort = 7778)
    {
        lock (_lifecycleLock)
        {
            int? cliOverride = TryReadCliPortOverride();
            bool isHeadless = Il2CppSymbolResolver.IsHeadlessRuntime();
            int basePort = ResolveEffectiveStartPort(port, isHeadless, cliOverride);

            if (IsRunning && Volatile.Read(ref _configuredBasePort) == basePort) return;
            if (IsRunning)
            {
                StopLocked();
            }

            bool allowAutoStep = !cliOverride.HasValue;
            int maxAttempts = allowAutoStep ? 16 : 1;
            Exception lastEx = null;
            int candidatePort = basePort;
            for (int attempt = 0; attempt < maxAttempts; attempt++, candidatePort++)
            {
                if (allowAutoStep && candidatePort == reservedHostWatchPort && candidatePort != basePort)
                {
                    candidatePort++;
                }
                if (candidatePort > 65535) break;

                CancellationTokenSource cts = null;
                HttpListener listener = null;
                try
                {
                    cts = new CancellationTokenSource();
                    listener = new HttpListener();
                    listener.Prefixes.Add($"http://127.0.0.1:{candidatePort}/");
                    listener.Start();
                    Volatile.Write(ref _port, candidatePort);
                    Volatile.Write(ref _configuredBasePort, basePort);
                    var activeListener = listener;
                    var token = cts.Token;
                    _cts = cts;
                    cts = null;
                    Volatile.Write(ref _listener, activeListener);
                    listener = null;
                    _loopTask = Task.Run(() => AcceptLoopAsync(activeListener, token));
                    string note = string.Empty;
                    if (isHeadless && !cliOverride.HasValue && port == DefaultListenPort && candidatePort == DefaultHeadlessListenPort)
                    {
                        note = " (headless default; keeps 7777 free for game client)";
                    }
                    else if (candidatePort != basePort)
                    {
                        note = $" (auto-stepped from {basePort}; port busy)";
                    }
                    Plugin.Log?.LogInfo(
                        $"[ODT-Telemetry] Control plane listening on http://127.0.0.1:{candidatePort}/{note} (remote_control={(RemoteControlEnabled ? "on" : "off")})");
                    return;
                }
                catch (HttpListenerException hlex) when (attempt + 1 < maxAttempts)
                {
                    lastEx = hlex;
                    if (listener != null)
                    {
                        try { listener.Stop(); } catch { }
                        try { listener.Close(); } catch { }
                    }
                    if (cts != null)
                    {
                        try { cts.Cancel(); } catch { }
                        try { cts.Dispose(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (listener != null)
                    {
                        try { listener.Stop(); } catch { }
                        try { listener.Close(); } catch { }
                    }
                    if (cts != null)
                    {
                        try { cts.Cancel(); } catch { }
                        try { cts.Dispose(); } catch { }
                    }
                    break;
                }
            }

            Plugin.Log?.LogError($"[ODT-Telemetry] Failed to start loopback server on port {basePort}: {lastEx}");
            StopLocked();
        }
    }

    internal void Stop()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        var listener = Interlocked.Exchange(ref _listener, null);
        var cts = Interlocked.Exchange(ref _cts, null);
        var loopTask = Interlocked.Exchange(ref _loopTask, null);

        // Cancel token BEFORE stopping/closing listener so AcceptLoopAsync observes cancellation immediately.
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (listener != null)
        {
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
        }

        if (loopTask != null)
        {
            try { loopTask.Wait(500); } catch { }
        }

        if (cts != null)
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private static readonly HttpClient HostWatchHttp = new() { Timeout = TimeSpan.FromMilliseconds(2500) };

    internal static void TriggerHostWatchAsync(int hostWatchPort, string mapId, string tag = "hotkey")
    {
        if (hostWatchPort < 1 || hostWatchPort > 65535)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Invalid host watch port {hostWatchPort}; ignoring trigger.");
            HudBanner.Flash($"Invalid host watch port ({hostWatchPort})", 3.0f);
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                string payload = TelemetryJson.Serialize(new
                {
                    map = mapId ?? "unknown",
                    tag,
                    qpc_ticks = QpcClock.Now()
                });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await HostWatchHttp.PostAsync($"http://127.0.0.1:{hostWatchPort}/trigger", content).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                HudBanner.Flash("Host deep capture triggered!", 2.5f);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Host watch trigger failed (is `telem watch` running on {hostWatchPort}?): {ex.Message}");
                HudBanner.Flash($"Host watch unreachable (:{hostWatchPort})", 3.0f);
            }
        });
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { break; }
            catch (HttpListenerException) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                Plugin.Log?.LogDebug($"[ODT-Telemetry] AcceptLoop note: {ex.Message}");
                continue;
            }

            // Do not pass ct to Task.Run so disposing _cts in Stop() can never throw ObjectDisposedException.
            _ = Task.Run(() => HandleContextAsync(ctx));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        if (!_requestGate.Wait(0))
        {
            await WriteJsonResponseAsync(ctx, 503, new { error = "Too many concurrent requests.", code = "server_busy" }).ConfigureAwait(false);
            return;
        }

        try
        {
            int statusCode = 200;
            object payload;

            try
            {
                string method = ctx.Request.HttpMethod.ToUpperInvariant();
                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path)) path = "/";

                if (!TryValidateRequestSecurity(ctx.Request, method, Port, out int secStatus, out string secError))
                {
                    statusCode = secStatus;
                    payload = new { error = secError, code = "request_rejected" };
                }
                else
                {
                    var query = ParseQuery(ctx.Request.QueryString);
                    bool remoteEnabled = RemoteControlEnabled;

                    if (method == "GET" && path == "/status")
                    {
                        payload = await _mainThread.RunAsync(_statusProvider).ConfigureAwait(false);
                    }
                    else if (method == "GET" && path == "/capabilities")
                    {
                        payload = await _mainThread.RunAsync(() => _registry.GetCapabilities(RemoteControlEnabled)).ConfigureAwait(false);
                    }
                    else if (method == "GET" && path.StartsWith("/snapshot/", StringComparison.OrdinalIgnoreCase))
                    {
                        string domain = Uri.UnescapeDataString(path.Substring("/snapshot/".Length));
                        if (!_registry.TryGetSnapshot(domain, out var handler))
                        {
                            statusCode = 404;
                            payload = new { error = $"Unknown snapshot domain '{domain}'" };
                        }
                        else
                        {
                            payload = await _mainThread.RunAsync(() => handler(query), timeoutMs: 30000).ConfigureAwait(false);
                        }
                    }
                    else if (method == "POST" && path.StartsWith("/action/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else
                        {
                            string rest = path.Substring("/action/".Length);
                            int slash = rest.IndexOf('/');
                            if (slash <= 0 || slash >= rest.Length - 1)
                            {
                                statusCode = 400;
                                payload = new { error = "Action path must be /action/<domain>/<verb>" };
                            }
                            else
                            {
                                string domain = Uri.UnescapeDataString(rest.Substring(0, slash));
                                string verb = Uri.UnescapeDataString(rest.Substring(slash + 1));
                                if (!_registry.TryGetAction(domain, verb, out var handler))
                                {
                                    statusCode = 404;
                                    payload = new { error = $"Unknown action '{domain}/{verb}'" };
                                }
                                else
                                {
                                    JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                                    payload = await _mainThread.RunAsync(() =>
                                    {
                                        EnsureRemoteControlEnabled(method, path);
                                        return handler(body);
                                    }, timeoutMs: 30000).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    else if (method == "POST" && path == "/capture/start")
                    {
                        JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                        string tag = body.GetString("tag") ?? "capture";
                        bool playerLoop = body.GetBool("enable_player_loop") ?? true;
                        payload = await _mainThread.RunAsync(() => _recorder.StartCapture(_capturesRoot, tag, playerLoop)).ConfigureAwait(false);
                    }
                    else if (method == "POST" && path == "/capture/stop")
                    {
                        var stopResult = await _mainThread.RunAsync(() =>
                        {
                            if (_bench != null && _bench.IsRunning)
                            {
                                return (Conflict: true, Handle: (CaptureHandle)null, Snapshot: (FrameSample[])null);
                            }
                            var h = _recorder.StopCaptureSnapshot(out var snap);
                            return (Conflict: false, Handle: h, Snapshot: snap);
                        }).ConfigureAwait(false);

                        if (stopResult.Conflict)
                        {
                            statusCode = 409;
                            payload = new { error = "Benchmark is active; use POST /bench/abort instead." };
                        }
                        else
                        {
                            await Task.Run(() => RingRecorder.WriteFramesCsv(stopResult.Handle.FramesCsvPath, stopResult.Snapshot)).ConfigureAwait(false);
                            payload = stopResult.Handle;
                        }
                    }
                    else if (method == "POST" && path == "/capture/flush")
                    {
                        JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                        float seconds = body.GetFloat("seconds") ?? 60f;
                        string tag = body.GetString("tag") ?? "replay";
                        bool includeDiag = body.GetBool("include_diagnostics") ?? Config.TelemetryConfig.ReplayIncludeDiagnostics.Value;
                        bool includeLogs = body.GetBool("include_logs") ?? Config.TelemetryConfig.ReplayIncludeDebugLogs.Value;
                        bool archiveZip = body.GetBool("archive_zip") ?? Config.TelemetryConfig.ReplayArchiveZip.Value;
                        bool scrubZip = body.GetBool("scrub_zip") ?? Config.TelemetryConfig.ScrubPersonalInfo.Value;
                        var flushResult = await _mainThread.RunAsync(() =>
                        {
                            _hangWatchdog?.BeginSuppress();
                            try
                            {
                                var h = _recorder.FlushReplaySnapshot(_capturesRoot, seconds, tag, out var snap, flashHud: true, deferEventsWrite: true);
                                var diag = ReplaySnapshotBundler.CaptureOnMainThread(
                                    _registry,
                                    _statusProvider,
                                    h,
                                    includeDiag,
                                    includeLogs,
                                    archiveZip,
                                    scrubZip,
                                    _heartbeatProvider?.Invoke(),
                                    _sessionDeltaProvider?.Invoke(),
                                    _previousSessionNoteProvider?.Invoke());
                                return (Handle: h, Snapshot: snap, Diag: diag);
                            }
                            finally
                            {
                                _hangWatchdog?.EndSuppress();
                            }
                        }, timeoutMs: 30000).ConfigureAwait(false);

                        await ReplaySnapshotBundler.WriteAllAsync(flushResult.Handle, flushResult.Snapshot, flushResult.Diag).ConfigureAwait(false);
                        payload = flushResult.Handle;
                    }
                    else if (method == "POST" && path == "/bench/run")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            string preset = body.GetString("preset");
                            string tagOverride = body.GetString("tag");
                            if (!string.IsNullOrEmpty(preset))
                            {
                                string presetsRoot = Path.GetFullPath(Path.Combine(Plugin.PluginDir, "presets"));
                                string presetPath = ResolveConfinedPresetPath(preset, presetsRoot);
                                var benchRes = await _mainThread.RunAsync(() =>
                                {
                                    EnsureRemoteControlEnabled(method, path);
                                    if (_bench != null && _bench.IsRunning)
                                        return (Conflict: true, Msg: "A benchmark is already running or finalizing.", Data: (object)null);
                                    if (_recorder != null && _recorder.IsCapturing)
                                        return (Conflict: true, Msg: "Stop active capture before starting a benchmark.", Data: (object)null);
                                    if ((_gpuProbe != null && _gpuProbe.IsRunning)
                                        || (_probes != null && _probes.IsRunning)
                                        || (_alloc != null && _alloc.IsRunning)
                                        || (_nativeProbe != null && _nativeProbe.IsRunning))
                                        return (Conflict: true, Msg: "Another profiler (gpuprobe, surgical probe, alloc profiler, or native probe) is active; wait for it to finish or stop it before starting a benchmark.", Data: (object)null);
                                    return (Conflict: false, Msg: (string)null, Data: _bench.StartFromPresetFile(presetPath, _capturesRoot, tagOverride));
                                }).ConfigureAwait(false);
                                if (benchRes.Conflict)
                                {
                                    statusCode = 409;
                                    payload = new { error = benchRes.Msg };
                                }
                                else
                                {
                                    payload = benchRes.Data;
                                }
                            }
                            else
                            {
                                var spec = body.ToObject<ExperimentSpec>();
                                var benchRes = await _mainThread.RunAsync(() =>
                                {
                                    EnsureRemoteControlEnabled(method, path);
                                    if (_bench != null && _bench.IsRunning)
                                        return (Conflict: true, Msg: "A benchmark is already running or finalizing.", Data: (object)null);
                                    if (_recorder != null && _recorder.IsCapturing)
                                        return (Conflict: true, Msg: "Stop active capture before starting a benchmark.", Data: (object)null);
                                    if ((_gpuProbe != null && _gpuProbe.IsRunning)
                                        || (_probes != null && _probes.IsRunning)
                                        || (_alloc != null && _alloc.IsRunning)
                                        || (_nativeProbe != null && _nativeProbe.IsRunning))
                                        return (Conflict: true, Msg: "Another profiler (gpuprobe, surgical probe, alloc profiler, or native probe) is active; wait for it to finish or stop it before starting a benchmark.", Data: (object)null);
                                    return (Conflict: false, Msg: (string)null, Data: _bench.Start(spec, _capturesRoot, tagOverride));
                                }).ConfigureAwait(false);
                                if (benchRes.Conflict)
                                {
                                    statusCode = 409;
                                    payload = new { error = benchRes.Msg };
                                }
                                else
                                {
                                    payload = benchRes.Data;
                                }
                            }
                        }
                    }
                    else if (method == "POST" && path == "/bench/abort")
                    {
                        JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                        string reason = body.GetString("reason") ?? "http_abort";
                        var abortResult = await _mainThread.RunAsync(() =>
                        {
                            object res = _bench.Abort(reason);
                            return (Result: res, WriteTask: _bench.CurrentWriteTask);
                        }).ConfigureAwait(false);

                        if (abortResult.WriteTask != null)
                        {
                            await abortResult.WriteTask.ConfigureAwait(false);
                        }
                        payload = abortResult.Result;
                    }
                    else if (method == "GET" && path == "/bench/status")
                    {
                        payload = await _mainThread.RunAsync(() => _bench.GetStatus()).ConfigureAwait(false);
                    }
                    else if (method == "POST" && path == "/probe/run")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            string preset = body.GetString("preset");
                            string explicitSaveDir = ResolveConfinedSaveDir(body.GetString("save_dir"), _capturesRoot);
                            var probeResult = await _mainThread.RunAsync(() =>
                            {
                                EnsureRemoteControlEnabled(method, path);
                                if (_bench != null && _bench.IsRunning)
                                    return (Conflict: true, Msg: "Benchmark is active; wait for it to finish or abort before starting a probe.", Data: (object)null);
                                if (_gpuProbe != null && _gpuProbe.IsRunning)
                                    return (Conflict: true, Msg: "GPU probe is active; wait for it to finish before starting a surgical probe.", Data: (object)null);
                                if (_alloc != null && _alloc.IsRunning)
                                    return (Conflict: true, Msg: "Allocation profiler is active; wait for it to finish before starting a surgical probe.", Data: (object)null);
                                if (_nativeProbe != null && _nativeProbe.IsRunning)
                                    return (Conflict: true, Msg: "Native probe is active; stop it before starting a surgical probe.", Data: (object)null);
                                if (_probes != null && _probes.IsRunning)
                                    return (Conflict: true, Msg: "A surgical probe is already running.", Data: (object)null);

                                ProbeSpec spec;
                                if (!string.IsNullOrEmpty(preset))
                                {
                                    if (!_registry.TryCreateProbePreset(preset, out spec))
                                        throw new ArgumentException($"Unknown probe preset '{preset}'");
                                    float? dur = body.GetFloat("duration_sec");
                                    if (dur.HasValue) spec.DurationSec = dur.Value;
                                    bool? callers = body.GetBool("capture_callers");
                                    if (callers.HasValue) spec.CaptureCallers = callers.Value;
                                    int? maxWalks = body.GetInt("max_stack_walks");
                                    if (maxWalks.HasValue) spec.MaxStackWalks = maxWalks.Value;
                                }
                                else
                                {
                                    spec = body.ToObject<ProbeSpec>();
                                }

                                if (spec != null && spec.CaptureCallers && spec.MaxStackWalks <= 0)
                                {
                                    spec.MaxStackWalks = 4000;
                                }

                                string saveDir = explicitSaveDir ?? _recorder.ActiveCapture?.Directory;
                                return (Conflict: false, Msg: (string)null, Data: _probes.Start(spec, saveDir));
                            }).ConfigureAwait(false);

                            if (probeResult.Conflict)
                            {
                                statusCode = 409;
                                payload = new { error = probeResult.Msg };
                            }
                            else
                            {
                                payload = probeResult.Data;
                            }
                        }
                    }
                    else if (method == "GET" && path == "/probe/status")
                    {
                        payload = await _mainThread.RunAsync(() => _probes.GetStatus()).ConfigureAwait(false);
                    }
                    else if (method == "POST" && path == "/gpuprobe/run")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else if (_gpuProbe == null)
                        {
                            statusCode = 503;
                            payload = new { error = "GPU probe runner not initialized." };
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            float dur = body.GetFloat("duration_sec") ?? 3.0f;
                            bool trackBuffers = body.GetBool("track_compute_buffers") ?? true;
                            bool hookD3d = body.GetBool("hook_d3d_context") ?? true;
                            string camFilter = body.GetString("camera");
                            var gpuRes = await _mainThread.RunAsync(() =>
                            {
                                EnsureRemoteControlEnabled(method, path);
                                if (_bench.IsRunning)
                                    return (Conflict: true, Msg: "Benchmark is active; wait for it to finish or abort before starting a GPU probe.", Data: (object)null);
                                if (_probes != null && _probes.IsRunning)
                                    return (Conflict: true, Msg: "Surgical Harmony probe is active; wait for it to finish before starting a GPU probe.", Data: (object)null);
                                if (_alloc != null && _alloc.IsRunning)
                                    return (Conflict: true, Msg: "Allocation profiler is active; wait for it to finish before starting a GPU probe.", Data: (object)null);
                                if (_nativeProbe != null && _nativeProbe.IsRunning)
                                    return (Conflict: true, Msg: "Native probe is active; stop it before starting a GPU probe.", Data: (object)null);
                                if (_gpuProbe.IsRunning)
                                    return (Conflict: true, Msg: "A GPU probe is already running.", Data: (object)null);
                                return (Conflict: false, Msg: (string)null, Data: _gpuProbe.Start(dur, trackBuffers, hookD3d, camFilter));
                            }).ConfigureAwait(false);
                            if (gpuRes.Conflict)
                            {
                                statusCode = 409;
                                payload = new { error = gpuRes.Msg };
                            }
                            else
                            {
                                payload = gpuRes.Data;
                            }
                        }
                    }
                    else if (method == "POST" && path == "/gpuprobe/stop")
                    {
                        if (_gpuProbe == null)
                        {
                            statusCode = 503;
                            payload = new { error = "GPU probe runner not initialized." };
                        }
                        else
                        {
                            payload = await _mainThread.RunAsync(() =>
                            {
                                _gpuProbe.StopEarly();
                                return _gpuProbe.GetStatus();
                            }).ConfigureAwait(false);
                        }
                    }
                    else if (method == "GET" && path == "/gpuprobe/status")
                    {
                        payload = _gpuProbe != null
                            ? await _mainThread.RunAsync(() => _gpuProbe.GetStatus()).ConfigureAwait(false)
                            : new { running = false, native_ready = false };
                    }
                    else if (method == "POST" && path == "/nprobe/peek")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else if (_nativeProbe == null)
                        {
                            statusCode = 503;
                            payload = new { error = "Native probe runner not initialized." };
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            string target = body.GetString("target");
                            string mod = body.GetString("module");
                            string rva = body.GetString("rva");
                            uint readBytes = body.GetUInt("bytes") ?? 64u;
                            long[] chain = null;
                            if (body.TryGetPropertyValue("chain", out var chainNode) && chainNode != null)
                            {
                                if (chainNode is JsonArray chArr)
                                {
                                    if (chArr.Count > 16)
                                    {
                                        throw new ArgumentException($"Pointer chain length {chArr.Count} exceeds maximum of 16 hops.");
                                    }
                                    if (chArr.Count > 0)
                                    {
                                        chain = new long[chArr.Count];
                                        for (int ci = 0; ci < chArr.Count; ci++)
                                        {
                                            JsonNode ct = chArr[ci];
                                            if (ct == null)
                                            {
                                                throw new ArgumentException($"chain[{ci}] must be an integer or hex/decimal offset string (got null).");
                                            }
                                            if (ct.IsIntegerNode(out long intVal))
                                            {
                                                chain[ci] = intVal;
                                            }
                                            else
                                            {
                                                string rawOff = ct.AsString();
                                                if (string.IsNullOrWhiteSpace(rawOff))
                                                {
                                                    throw new ArgumentException($"chain[{ci}] must be a non-empty integer or hex/decimal offset string.");
                                                }
                                                chain[ci] = OdtTelemetry.Shared.Contracts.NativeProbeSpecParser.ParseInt64HexOrDec(rawOff, $"chain[{ci}]");
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    string chainStr = chainNode.AsString();
                                    if (!string.IsNullOrWhiteSpace(chainStr))
                                    {
                                        chain = OdtTelemetry.Shared.Contracts.NativeProbeSpecParser.ParseChainOffsets(chainStr);
                                    }
                                }
                            }

                            payload = await _mainThread.RunAsync(() =>
                            {
                                EnsureRemoteControlEnabled(method, path);
                                return _nativeProbe.PeekMemory(target, mod, rva, chain, readBytes);
                            }).ConfigureAwait(false);
                        }
                    }
                    else if (method == "POST" && path == "/nprobe/run")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else if (!Plugin.EffectiveLiveCSharpEvalEnabled)
                        {
                            statusCode = 403;
                            payload = new
                            {
                                error = "Native probe hooking is disabled (triple-gated for safety). Run 'telem.dev on' in the ~ console or enable 'Enable Live C# Eval' in F12 -> Control Plane.",
                                code = "live_eval_disabled"
                            };
                        }
                        else if (_nativeProbe == null)
                        {
                            statusCode = 503;
                            payload = new { error = "Native probe runner not initialized." };
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            var npRes = await _mainThread.RunAsync(() =>
                            {
                                EnsureRemoteControlEnabled(method, path);
                                if (!Plugin.EffectiveLiveCSharpEvalEnabled)
                                    throw new UnauthorizedAccessException("Native probe hooking requires 'telem.dev on' or 'Enable Live C# Eval'.");
                                if (_bench != null && _bench.IsRunning)
                                    return (Conflict: true, Msg: "Benchmark is active; wait for it to finish or abort first.", Data: (object)null);
                                if (_probes != null && _probes.IsRunning)
                                    return (Conflict: true, Msg: "Surgical Harmony probe is active; wait for it to finish first.", Data: (object)null);
                                if (_gpuProbe != null && _gpuProbe.IsRunning)
                                    return (Conflict: true, Msg: "GPU probe is active; wait for it to finish first.", Data: (object)null);
                                if (_alloc != null && _alloc.IsRunning)
                                    return (Conflict: true, Msg: "Allocation profiler is active; wait for it to finish first.", Data: (object)null);
                                if (_nativeProbe.IsRunning)
                                    return (Conflict: true, Msg: "A native probe is already running; call POST /nprobe/stop first.", Data: (object)null);
                                return (Conflict: false, Msg: (string)null, Data: _nativeProbe.Start(body));
                            }).ConfigureAwait(false);

                            if (npRes.Conflict)
                            {
                                statusCode = 409;
                                payload = new { error = npRes.Msg };
                            }
                            else
                            {
                                payload = npRes.Data;
                            }
                        }
                    }
                    else if (method == "POST" && path == "/nprobe/stop")
                    {
                        if (_nativeProbe == null)
                        {
                            statusCode = 503;
                            payload = new { error = "Native probe runner not initialized." };
                        }
                        else
                        {
                            payload = await _mainThread.RunAsync(() => _nativeProbe.StopEarly()).ConfigureAwait(false);
                        }
                    }
                    else if (method == "GET" && path == "/nprobe/status")
                    {
                        payload = _nativeProbe != null
                            ? await _mainThread.RunAsync(() => _nativeProbe.GetStatus()).ConfigureAwait(false)
                            : new { running = false, active = false, native_ready = false };
                    }
                    else if (method == "POST" && path == "/alloc/run")
                    {
                        if (!remoteEnabled)
                        {
                            statusCode = 403;
                            payload = BuildRemoteControlDisabledPayload(method, path);
                        }
                        else
                        {
                            JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                            float dur = body.GetFloat("duration_sec") ?? 5.0f;
                            uint stride = body.GetUInt("sample_stride_bytes") ?? 4096u;
                            uint large = body.GetUInt("large_alloc_bytes") ?? 1024u;
                            bool stacks = body.GetBool("capture_stacks") ?? true;
                            uint topTypes = body.GetUInt("top_types") ?? 40u;
                            uint topStacks = body.GetUInt("top_stacks") ?? 50u;
                            bool gcAfter = body.GetBool("gc_after") ?? false;
                            string explicitSaveDir = ResolveConfinedSaveDir(body.GetString("save_dir"), _capturesRoot);

                            var allocResult = await _mainThread.RunAsync(() =>
                            {
                                EnsureRemoteControlEnabled(method, path);
                                if (_bench != null && _bench.IsRunning)
                                    return (Conflict: true, Msg: "Benchmark is active; wait for it to finish or abort first.", Data: (object)null);
                                if (_probes != null && _probes.IsRunning)
                                    return (Conflict: true, Msg: "Surgical Harmony probe is active; wait for it to finish first.", Data: (object)null);
                                if (_gpuProbe != null && _gpuProbe.IsRunning)
                                    return (Conflict: true, Msg: "GPU probe is active; wait for it to finish first.", Data: (object)null);
                                if (_nativeProbe != null && _nativeProbe.IsRunning)
                                    return (Conflict: true, Msg: "Native probe is active; stop it first.", Data: (object)null);
                                if (_alloc.IsRunning)
                                    return (Conflict: true, Msg: "An allocation profiler run is already active.", Data: (object)null);

                                string saveDir = explicitSaveDir ?? _recorder.ActiveCapture?.Directory;
                                return (Conflict: false, Msg: (string)null,
                                    Data: _alloc.Start(dur, stride, large, stacks, topTypes, topStacks, gcAfter, saveDir));
                            }).ConfigureAwait(false);

                            if (allocResult.Conflict)
                            {
                                statusCode = 409;
                                payload = new { error = allocResult.Msg };
                            }
                            else
                            {
                                payload = allocResult.Data;
                            }
                        }
                    }
                    else if (method == "GET" && path == "/alloc/status")
                    {
                        payload = await _mainThread.RunAsync(() => _alloc.GetStatus()).ConfigureAwait(false);
                    }
                    else if (method == "POST" && path == "/alloc/stop")
                    {
                        payload = await _mainThread.RunAsync(() => _alloc.StopEarly()).ConfigureAwait(false);
                    }
                    else if (method == "POST" && (path == "/jit/resolve" || path == "/il2cpp/resolve"))
                    {
                        JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                        var addrs = new List<string>();
                        if (body.GetArray("addresses") is JsonArray addrArr)
                        {
                            for (int ai = 0; ai < addrArr.Count; ai++)
                            {
                                string s = addrArr[ai]?.AsString();
                                if (!string.IsNullOrWhiteSpace(s)) addrs.Add(s);
                            }
                        }
                        if (addrs.Count > MaxJitResolveAddresses)
                        {
                            throw new ArgumentException($"Too many addresses in {path} request ({addrs.Count} > {MaxJitResolveAddresses}).");
                        }
                        bool sig = body.GetBool("signature") ?? false;
                        payload = await _mainThread.RunAsync(() => Il2CppSymbolResolver.ResolveBatch(addrs, sig), timeoutMs: 30000).ConfigureAwait(false);
                    }
                    else if (method == "POST" && path == "/etw/marker")
                    {
                        JsonObject body = await ReadBodyJsonAsync(ctx.Request).ConfigureAwait(false);
                        string kind = body.GetString("kind") ?? "CustomMarker";
                        string detail = body.GetString("detail") ?? string.Empty;
                        if (detail.Length > MaxEtwDetailLength)
                        {
                            detail = detail.Substring(0, MaxEtwDetailLength);
                        }
                        int phaseIdx = body.GetInt("phase_idx") ?? _recorder.ActivePhaseIdx;
                        bool isSettle = body.GetBool("is_settle") ?? _recorder.ActiveIsSettle;
                        EtwEmitter.Emit(kind, detail, phaseIdx, isSettle);
                        EventBus.Emit(kind, "etw", new { detail, phase_idx = phaseIdx, is_settle = isSettle });
                        payload = new { emitted = true, etw_registered = EtwEmitter.IsRegistered };
                    }
                    else
                    {
                        statusCode = 404;
                        payload = new { error = $"Not found: {method} {path}" };
                    }
                }
            }
            catch (RemoteControlDisabledException ex)
            {
                statusCode = 403;
                payload = new { error = ex.Message, code = "remote_control_disabled" };
            }
            catch (UnauthorizedAccessException ex)
            {
                statusCode = 403;
                payload = new { error = ex.Message, code = "forbidden" };
            }
            catch (UnsupportedMediaTypeException ex)
            {
                statusCode = 415;
                payload = new { error = ex.Message, code = "unsupported_media_type" };
            }
            catch (RequestTimeoutException ex)
            {
                statusCode = 408;
                payload = new { error = ex.Message, code = "request_timeout" };
            }
            catch (TimeoutException ex)
            {
                statusCode = 504;
                payload = new { error = ex.Message, code = "main_thread_timeout" };
            }
            catch (KeyNotFoundException ex)
            {
                statusCode = 404;
                payload = new { error = ex.Message, code = "not_found", exception = ex.GetType().FullName };
            }
            catch (FileNotFoundException ex)
            {
                statusCode = 404;
                payload = new { error = ex.Message, code = "not_found", exception = ex.GetType().FullName };
            }
            catch (MissingMemberException ex)
            {
                statusCode = 404;
                payload = new { error = ex.Message, code = "not_found", exception = ex.GetType().FullName };
            }
            catch (TypeLoadException ex)
            {
                statusCode = 404;
                payload = new { error = ex.Message, code = "not_found", exception = ex.GetType().FullName };
            }
            catch (OperationCanceledException ex)
            {
                statusCode = 503;
                payload = new { error = ex.Message, code = "service_unavailable" };
            }
            catch (JsonException ex)
            {
                statusCode = 400;
                payload = new { error = ex.Message, exception = ex.GetType().FullName };
            }
            catch (ArgumentException ex)
            {
                statusCode = 400;
                payload = new { error = ex.Message, exception = ex.GetType().FullName };
            }
            catch (FormatException ex)
            {
                statusCode = 400;
                payload = new { error = ex.Message, exception = ex.GetType().FullName };
            }
            catch (OverflowException ex)
            {
                statusCode = 400;
                payload = new { error = ex.Message, exception = ex.GetType().FullName };
            }
            catch (Exception ex)
            {
                statusCode = 500;
                Plugin.Log?.LogWarning($"[ODT-Telemetry] HTTP 500 on {ctx?.Request?.HttpMethod} {ctx?.Request?.Url?.AbsolutePath}: {ex}");
                payload = new { error = ex.Message, exception = ex.GetType().FullName };
            }

            await WriteJsonResponseAsync(ctx, statusCode, payload).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private static async Task WriteJsonResponseAsync(HttpListenerContext ctx, int statusCode, object payload)
    {
        var envelope = new
        {
            ok = statusCode >= 200 && statusCode < 300,
            qpc_ticks = QpcClock.Now(),
            qpc_freq = QpcClock.Frequency,
            data = statusCode >= 200 && statusCode < 300 ? payload : null,
            error = statusCode >= 200 && statusCode < 300 ? null : payload
        };

        byte[] bytes;
        try
        {
            bytes = Encoding.UTF8.GetBytes(TelemetryJson.Serialize(envelope));
        }
        catch (Exception serEx)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to serialize HTTP response for {ctx?.Request?.HttpMethod} {ctx?.Request?.Url?.AbsolutePath}: {serEx.Message}");
            statusCode = 500;
            var fallback = new
            {
                ok = false,
                qpc_ticks = QpcClock.Now(),
                qpc_freq = QpcClock.Frequency,
                data = (object)null,
                error = new { error = $"Response serialization failed: {serEx.Message}", exception = serEx.GetType().FullName }
            };
            bytes = Encoding.UTF8.GetBytes(TelemetryJson.Serialize(fallback));
        }

        bool writeOk = false;
        try
        {
            ctx.Response.StatusCode = statusCode;
            if (statusCode >= 400)
            {
                ctx.Response.KeepAlive = false;
            }
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            writeOk = true;
        }
        catch
        {
            // Client disconnected or socket write failed.
        }
        finally
        {
            if (writeOk)
            {
                try { ctx.Response.Close(); }
                catch { try { ctx.Response.Abort(); } catch { } }
            }
            else
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }
    }

    private void EnsureRemoteControlEnabled(string method, string path)
    {
        if (!RemoteControlEnabled)
        {
            throw new RemoteControlDisabledException(BuildRemoteControlDisabledMessage(method, path));
        }
    }

    private static string BuildRemoteControlDisabledMessage(string method, string path)
        => $"Remote control is disabled. Enable 'Control Plane -> Enable Remote Control' in BepInEx F12 config (or com.odt.telemetry.cfg) to use {method} {path}.";

    private static object BuildRemoteControlDisabledPayload(string method, string path)
    {
        return new
        {
            error = BuildRemoteControlDisabledMessage(method, path),
            code = "remote_control_disabled"
        };
    }

    private static bool TryValidateRequestSecurity(
        HttpListenerRequest req,
        string method,
        int expectedPort,
        out int statusCode,
        out string error)
    {
        if (req.RemoteEndPoint?.Address == null || !IPAddress.IsLoopback(req.RemoteEndPoint.Address))
        {
            statusCode = 403;
            error = "Only loopback requests (127.0.0.1 / ::1) are allowed.";
            return false;
        }

        string hostHeader = req.Headers["Host"];
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            hostHeader = req.UserHostName;
        }
        if (!IsAllowedLoopbackHost(hostHeader, expectedPort))
        {
            statusCode = 403;
            error = "Rejected non-loopback Host header (DNS rebinding protection).";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(req.Headers["Origin"]))
        {
            statusCode = 403;
            error = "Cross-origin browser requests (Origin header) are blocked by the loopback control plane.";
            return false;
        }

        string secFetchSite = req.Headers["Sec-Fetch-Site"];
        if (!string.IsNullOrWhiteSpace(secFetchSite))
        {
            string site = secFetchSite.Trim();
            if (method == "POST" || !string.Equals(site, "none", StringComparison.OrdinalIgnoreCase))
            {
                statusCode = 403;
                error = $"Browser fetch requests with Sec-Fetch-Site '{site}' are blocked by the loopback control plane.";
                return false;
            }
        }

        string referer = req.Headers["Referer"];
        if (!string.IsNullOrWhiteSpace(referer) && !IsAllowedLoopbackReferer(referer, expectedPort))
        {
            statusCode = 403;
            error = "Requests with a non-loopback Referer header are blocked by the loopback control plane.";
            return false;
        }

        if (method == "OPTIONS")
        {
            statusCode = 403;
            error = "CORS preflight requests are not allowed on the loopback control plane.";
            return false;
        }

        if (method == "POST")
        {
            string mediaType = ExtractMediaType(req.ContentType);
            if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                statusCode = 415;
                error = string.IsNullOrEmpty(mediaType)
                    ? "POST requests must specify Content-Type: application/json."
                    : $"POST requests must use Content-Type: application/json (got '{mediaType}').";
                return false;
            }
        }

        statusCode = 200;
        error = null;
        return true;
    }

    internal static string ResolveConfinedPresetPath(string preset, string presetsRoot)
    {
        if (string.IsNullOrWhiteSpace(preset))
            throw new ArgumentException("Preset path must not be empty.");

        string trimmed = preset.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.IndexOf(':') >= 0 ||
            Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException("Preset must be a relative path inside the presets directory.");
        }

        string rootFull = Path.GetFullPath(presetsRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootPrefix = rootFull + Path.DirectorySeparatorChar;
        string candidateFull = Path.GetFullPath(Path.Combine(rootFull, trimmed));

        if (!candidateFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
            candidateFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            throw new ArgumentException("Preset path escapes the presets directory.");
        }

        return candidateFull;
    }

    internal static string ResolveConfinedSaveDir(string saveDir, string capturesRoot)
    {
        if (string.IsNullOrWhiteSpace(saveDir)) return null;

        string trimmed = saveDir.Trim();
        if (trimmed.IndexOf('\0') >= 0 ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("save_dir must be a local path inside the captures directory.");
        }

        string rootFull = Path.GetFullPath(capturesRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootPrefix = rootFull + Path.DirectorySeparatorChar;

        string candidateFull = (Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(rootFull, trimmed)))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (candidateFull.StartsWith("\\\\", StringComparison.Ordinal) ||
            (!string.Equals(candidateFull, rootFull, StringComparison.OrdinalIgnoreCase) &&
             !candidateFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("save_dir must reside inside the telemetry captures directory.");
        }

        return candidateFull;
    }

    internal static bool IsAllowedLoopbackHost(string hostHeader, int expectedPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        string trimmed = hostHeader.Trim();
        string hostPart;
        string portPart = null;

        if (trimmed[0] == '[')
        {
            int close = trimmed.IndexOf(']');
            if (close <= 1) return false;
            hostPart = trimmed.Substring(1, close - 1);
            if (close < trimmed.Length - 1)
            {
                if (trimmed[close + 1] != ':') return false;
                portPart = trimmed.Substring(close + 2);
            }
        }
        else
        {
            int colon = trimmed.IndexOf(':');
            if (colon >= 0)
            {
                if (trimmed.IndexOf(':', colon + 1) >= 0) return false;
                hostPart = trimmed.Substring(0, colon);
                portPart = trimmed.Substring(colon + 1);
            }
            else
            {
                hostPart = trimmed;
            }
        }

        bool isLoopbackName =
            string.Equals(hostPart, "127.0.0.1", StringComparison.Ordinal) ||
            string.Equals(hostPart, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hostPart, "::1", StringComparison.Ordinal);
        if (!isLoopbackName) return false;

        if (portPart != null)
        {
            if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) ||
                parsedPort != expectedPort)
            {
                return false;
            }
        }
        else if (expectedPort != 80)
        {
            return false;
        }
        return true;
    }

    internal static bool IsAllowedLoopbackReferer(string referer, int expectedPort)
    {
        if (string.IsNullOrWhiteSpace(referer)) return true;
        if (!Uri.TryCreate(referer.Trim(), UriKind.Absolute, out Uri uri)) return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port != expectedPort) return false;
        return string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "::1", StringComparison.Ordinal) ||
               string.Equals(uri.Host, "[::1]", StringComparison.Ordinal);
    }

    private static string ExtractMediaType(string contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return string.Empty;
        int semi = contentType.IndexOf(';');
        string raw = semi >= 0 ? contentType.Substring(0, semi) : contentType;
        return raw.Trim();
    }

    private static Encoding ResolveRequestEncoding(HttpListenerRequest req)
    {
        string contentType = req.ContentType;
        if (!string.IsNullOrEmpty(contentType))
        {
            int idx = contentType.IndexOf("charset=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string charset = contentType.Substring(idx + "charset=".Length).Trim();
                int semi = charset.IndexOf(';');
                if (semi >= 0) charset = charset.Substring(0, semi).Trim();
                charset = charset.Trim('"', '\'');
                if (!string.IsNullOrEmpty(charset))
                {
                    try { return Encoding.GetEncoding(charset); }
                    catch { /* fall back to UTF-8 */ }
                }
            }
        }
        return Encoding.UTF8;
    }

    private static async Task<JsonObject> ReadBodyJsonAsync(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return new JsonObject(TelemetryJson.NodeOptions);
        if (req.ContentLength64 > MaxRequestBodyBytes)
        {
            throw new ArgumentException($"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.");
        }
        if (!string.Equals(ExtractMediaType(req.ContentType), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnsupportedMediaTypeException("POST requests with a non-empty body must specify Content-Type: application/json.");
        }

        // Single timeout authority (delayTask) avoids racing readCts against delayTask.
        using var readCts = new CancellationTokenSource();
        using var delayCts = new CancellationTokenSource();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        var stream = req.InputStream;
        Task delayTask = Task.Delay(BodyReadTimeoutMs, delayCts.Token);

        try
        {
            while (true)
            {
                Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, readCts.Token);
                Task winner = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (winner != readTask)
                {
                    readCts.Cancel();
                    _ = readTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new RequestTimeoutException($"Request body read timed out after {BodyReadTimeoutMs} ms.");
                }

                int read = await readTask.ConfigureAwait(false);
                if (read <= 0) break;

                total += read;
                if (total > MaxRequestBodyBytes)
                {
                    throw new ArgumentException($"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.");
                }
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            delayCts.Cancel();
        }

        if (total == 0) return new JsonObject(TelemetryJson.NodeOptions);
        Encoding encoding = ResolveRequestEncoding(req);
        string text = encoding.GetString(ms.GetBuffer(), 0, total);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject(TelemetryJson.NodeOptions);
        return TelemetryJson.ParseObject(text);
    }

    private static Dictionary<string, string> ParseQuery(System.Collections.Specialized.NameValueCollection qs)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (qs == null) return dict;
        foreach (string key in qs.AllKeys)
        {
            if (key != null) dict[key] = qs[key] ?? string.Empty;
        }
        return dict;
    }
}
