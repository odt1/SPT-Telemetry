using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace OdtTelemetry.Core;

// Loopback-only (127.0.0.1) HTTP/JSON control plane allowing host CLI (`just telem`)
// to inspect state, trigger snapshots/captures/benchmarks/probes, and resolve live Mono JIT
// symbols without ever Alt-Tabbing out of EFT.
internal sealed class LoopbackServer
{
    private readonly int _port;
    private readonly MainThreadQueue _mainThread;
    private readonly TelemetryRegistry _registry;
    private readonly RingRecorder _recorder;
    private readonly BenchRunner _bench;
    private readonly SurgicalProbeRunner _probes;
    private readonly string _capturesRoot;
    private readonly Func<object> _statusProvider;

    private HttpListener _listener;
    private CancellationTokenSource _cts;
    private Task _loopTask;

    internal int Port => _port;
    internal bool IsRunning => _listener != null && _listener.IsListening;

    internal LoopbackServer(
        int port,
        MainThreadQueue mainThread,
        TelemetryRegistry registry,
        RingRecorder recorder,
        BenchRunner bench,
        SurgicalProbeRunner probes,
        string capturesRoot,
        Func<object> statusProvider)
    {
        _port = port;
        _mainThread = mainThread;
        _registry = registry;
        _recorder = recorder;
        _bench = bench;
        _probes = probes;
        _capturesRoot = capturesRoot;
        _statusProvider = statusProvider;
    }

    internal void Start()
    {
        if (IsRunning) return;
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            Plugin.Log?.LogInfo($"[ODT-Telemetry] Control plane listening on http://127.0.0.1:{_port}/");
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] Failed to start loopback server on port {_port}: {ex}");
            Stop();
        }
    }

    internal void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    internal static void TriggerHostWatchAsync(int hostWatchPort, string mapId, string tag = "hotkey")
    {
        Task.Run(() =>
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create($"http://127.0.0.1:{hostWatchPort}/trigger");
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Timeout = 2500;
                string payload = JsonConvert.SerializeObject(new
                {
                    map = mapId ?? "unknown",
                    tag,
                    qpc_ticks = Stopwatch.GetTimestamp()
                });
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                using var resp = (HttpWebResponse)req.GetResponse();
                HudBanner.Flash("Host deep capture triggered!", 2.5f);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Host watch trigger failed (is `just telem watch` running on {hostWatchPort}?): {ex.Message}");
                HudBanner.Flash($"Host watch unreachable (:{hostWatchPort})", 3.0f);
            }
        });
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { break; }
            catch (HttpListenerException) { break; }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug($"[ODT-Telemetry] AcceptLoop note: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(ctx), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        int statusCode = 200;
        object payload;

        try
        {
            string method = ctx.Request.HttpMethod.ToUpperInvariant();
            string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path)) path = "/";
            var query = ParseQuery(ctx.Request.QueryString);
            JObject body = method == "POST" ? ReadBodyJson(ctx.Request) : new JObject();

            if (method == "GET" && path == "/status")
            {
                payload = await _mainThread.RunAsync(_statusProvider).ConfigureAwait(false);
            }
            else if (method == "GET" && path == "/capabilities")
            {
                payload = await _mainThread.RunAsync(() => _registry.GetCapabilities()).ConfigureAwait(false);
            }
            else if (method == "GET" && path.StartsWith("/snapshot/", StringComparison.OrdinalIgnoreCase))
            {
                string domain = path.Substring("/snapshot/".Length);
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
                string rest = path.Substring("/action/".Length);
                int slash = rest.IndexOf('/');
                if (slash <= 0 || slash >= rest.Length - 1)
                {
                    statusCode = 400;
                    payload = new { error = "Action path must be /action/<domain>/<verb>" };
                }
                else
                {
                    string domain = rest.Substring(0, slash);
                    string verb = rest.Substring(slash + 1);
                    if (!_registry.TryGetAction(domain, verb, out var handler))
                    {
                        statusCode = 404;
                        payload = new { error = $"Unknown action '{domain}/{verb}'" };
                    }
                    else
                    {
                        payload = await _mainThread.RunAsync(() => handler(body), timeoutMs: 30000).ConfigureAwait(false);
                    }
                }
            }
            else if (method == "POST" && path == "/capture/start")
            {
                string tag = body.Value<string>("tag") ?? "capture";
                bool playerLoop = body.Value<bool?>("enable_player_loop") ?? true;
                payload = await _mainThread.RunAsync(() => _recorder.StartCapture(_capturesRoot, tag, playerLoop)).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/capture/stop")
            {
                payload = await _mainThread.RunAsync(() => _recorder.StopCapture()).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/capture/flush")
            {
                float seconds = body.Value<float?>("seconds") ?? 60f;
                string tag = body.Value<string>("tag") ?? "replay";
                payload = await _mainThread.RunAsync(() => _recorder.FlushReplay(_capturesRoot, seconds, tag)).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/bench/run")
            {
                string preset = body.Value<string>("preset");
                if (!string.IsNullOrEmpty(preset))
                {
                    string presetPath = Path.IsPathRooted(preset)
                        ? preset
                        : Path.Combine(Plugin.PluginDir, "presets", preset);
                    payload = await _mainThread.RunAsync(() => _bench.StartFromPresetFile(presetPath, _capturesRoot)).ConfigureAwait(false);
                }
                else
                {
                    var spec = body.ToObject<ExperimentSpec>();
                    payload = await _mainThread.RunAsync(() => _bench.Start(spec, _capturesRoot)).ConfigureAwait(false);
                }
            }
            else if (method == "POST" && path == "/bench/abort")
            {
                string reason = body.Value<string>("reason") ?? "http_abort";
                payload = await _mainThread.RunAsync(() => _bench.Abort(reason)).ConfigureAwait(false);
            }
            else if (method == "GET" && path == "/bench/status")
            {
                payload = await _mainThread.RunAsync(() => _bench.GetStatus()).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/probe/run")
            {
                string preset = body.Value<string>("preset");
                string saveDir = body.Value<string>("save_dir") ?? _recorder.ActiveCapture?.Directory;
                payload = await _mainThread.RunAsync(() =>
                {
                    ProbeSpec spec;
                    if (!string.IsNullOrEmpty(preset))
                    {
                        if (!_registry.TryCreateProbePreset(preset, out spec))
                            throw new ArgumentException($"Unknown probe preset '{preset}'");
                        float? dur = body.Value<float?>("duration_sec");
                        if (dur.HasValue) spec.DurationSec = dur.Value;
                        bool? callers = body.Value<bool?>("capture_callers");
                        if (callers.HasValue) spec.CaptureCallers = callers.Value;
                    }
                    else
                    {
                        spec = body.ToObject<ProbeSpec>();
                    }
                    return _probes.Start(spec, saveDir);
                }).ConfigureAwait(false);
            }
            else if (method == "GET" && path == "/probe/status")
            {
                payload = await _mainThread.RunAsync(() => _probes.GetStatus()).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/jit/resolve")
            {
                var addrs = body["addresses"]?.ToObject<List<string>>() ?? new List<string>();
                bool sig = body.Value<bool?>("signature") ?? false;
                payload = await _mainThread.RunAsync(() => JitResolver.ResolveBatch(addrs, sig), timeoutMs: 30000).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/etw/marker")
            {
                string kind = body.Value<string>("kind") ?? "CustomMarker";
                string detail = body.Value<string>("detail") ?? string.Empty;
                int phaseIdx = body.Value<int?>("phase_idx") ?? _recorder.ActivePhaseIdx;
                bool isSettle = body.Value<bool?>("is_settle") ?? _recorder.ActiveIsSettle;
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
        catch (Exception ex)
        {
            statusCode = 500;
            payload = new { error = ex.Message, exception = ex.GetType().FullName };
        }

        var envelope = new
        {
            ok = statusCode >= 200 && statusCode < 300,
            qpc_ticks = Stopwatch.GetTimestamp(),
            qpc_freq = Stopwatch.Frequency,
            data = statusCode >= 200 && statusCode < 300 ? payload : null,
            error = statusCode >= 200 && statusCode < 300 ? null : payload
        };

        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(envelope, Formatting.None));
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
        catch
        {
            // Client disconnected.
        }
    }

    private static JObject ReadBodyJson(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return new JObject();
        using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        string text = sr.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text)) return new JObject();
        return JObject.Parse(text);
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
