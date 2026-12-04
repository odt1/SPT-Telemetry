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

// Loopback-only (127.0.0.1) HTTP/JSON control plane allowing the host CLI (`telem`)
// to inspect state, trigger snapshots/captures/benchmarks/probes, and resolve live Mono JIT
// symbols without ever Alt-Tabbing out of EFT.
internal sealed class LoopbackServer
{
    private const int MaxRequestBodyBytes = 4 * 1024 * 1024; // 4 MB
    private static readonly JsonSerializerSettings ResponseJsonSettings = new()
    {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    };

    private readonly int _port;
    private readonly MainThreadQueue _mainThread;
    private readonly TelemetryRegistry _registry;
    private readonly RingRecorder _recorder;
    private readonly BenchRunner _bench;
    private readonly SurgicalProbeRunner _probes;
    private readonly AllocProfilerRunner _alloc;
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
        AllocProfilerRunner alloc,
        string capturesRoot,
        Func<object> statusProvider)
    {
        _port = port;
        _mainThread = mainThread;
        _registry = registry;
        _recorder = recorder;
        _bench = bench;
        _probes = probes;
        _alloc = alloc;
        _capturesRoot = capturesRoot;
        _statusProvider = statusProvider;
    }

    internal void Start()
    {
        if (IsRunning) return;
        try
        {
            var cts = new CancellationTokenSource();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            listener.Start();
            _cts = cts;
            _listener = listener;
            var token = cts.Token;
            _loopTask = Task.Run(() => AcceptLoopAsync(listener, token));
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
        var listener = Interlocked.Exchange(ref _listener, null);
        var cts = Interlocked.Exchange(ref _cts, null);
        var loopTask = Interlocked.Exchange(ref _loopTask, null);

        // Stop listener first so GetContextAsync() unblocks immediately.
        if (listener != null)
        {
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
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
                    qpc_ticks = QpcClock.Now()
                });
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                using var resp = (HttpWebResponse)req.GetResponse();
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
        while (!ct.IsCancellationRequested && listener.IsListening)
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
                Plugin.Log?.LogDebug($"[ODT-Telemetry] AcceptLoop note: {ex.Message}");
                continue;
            }

            // Do not pass ct to Task.Run so disposing _cts in Stop() can never throw ObjectDisposedException.
            _ = Task.Run(() => HandleContextAsync(ctx));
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
                var stopResult = await _mainThread.RunAsync(() =>
                {
                    if (_bench.IsRunning)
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
                float seconds = body.Value<float?>("seconds") ?? 60f;
                string tag = body.Value<string>("tag") ?? "replay";
                bool includeDiag = body.Value<bool?>("include_diagnostics") ?? Config.TelemetryConfig.ReplayIncludeDiagnostics.Value;
                bool includeLogs = body.Value<bool?>("include_logs") ?? Config.TelemetryConfig.ReplayIncludeDebugLogs.Value;
                var flushResult = await _mainThread.RunAsync(() =>
                {
                    var h = _recorder.FlushReplaySnapshot(_capturesRoot, seconds, tag, out var snap, flashHud: true);
                    var diag = ReplaySnapshotBundler.CaptureOnMainThread(
                        _registry,
                        _statusProvider,
                        h,
                        includeDiag,
                        includeLogs);
                    return (Handle: h, Snapshot: snap, Diag: diag);
                }, timeoutMs: 30000).ConfigureAwait(false);

                await ReplaySnapshotBundler.WriteAllAsync(flushResult.Handle, flushResult.Snapshot, flushResult.Diag).ConfigureAwait(false);
                payload = flushResult.Handle;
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
                string preset = body.Value<string>("preset");
                string explicitSaveDir = body.Value<string>("save_dir");
                var probeResult = await _mainThread.RunAsync(() =>
                {
                    if (_bench.IsRunning)
                    {
                        return (Conflict: true, Data: (object)null);
                    }

                    ProbeSpec spec;
                    if (!string.IsNullOrEmpty(preset))
                    {
                        if (!_registry.TryCreateProbePreset(preset, out spec))
                            throw new ArgumentException($"Unknown probe preset '{preset}'");
                        float? dur = body.Value<float?>("duration_sec");
                        if (dur.HasValue) spec.DurationSec = dur.Value;
                        bool? callers = body.Value<bool?>("capture_callers");
                        if (callers.HasValue) spec.CaptureCallers = callers.Value;
                        int? maxWalks = body.Value<int?>("max_stack_walks");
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
                    return (Conflict: false, Data: _probes.Start(spec, saveDir));
                }).ConfigureAwait(false);

                if (probeResult.Conflict)
                {
                    statusCode = 409;
                    payload = new { error = "Benchmark is active; wait for it to finish or abort before starting a probe." };
                }
                else
                {
                    payload = probeResult.Data;
                }
            }
            else if (method == "GET" && path == "/probe/status")
            {
                payload = await _mainThread.RunAsync(() => _probes.GetStatus()).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/alloc/run")
            {
                float dur = body.Value<float?>("duration_sec") ?? 5.0f;
                uint stride = body.Value<uint?>("sample_stride_bytes") ?? 4096u;
                uint large = body.Value<uint?>("large_alloc_bytes") ?? 1024u;
                bool stacks = body.Value<bool?>("capture_stacks") ?? true;
                uint topTypes = body.Value<uint?>("top_types") ?? 40u;
                uint topStacks = body.Value<uint?>("top_stacks") ?? 50u;
                bool gcAfter = body.Value<bool?>("gc_after") ?? false;
                string explicitSaveDir = body.Value<string>("save_dir");

                var allocResult = await _mainThread.RunAsync(() =>
                {
                    if (_bench.IsRunning)
                        return (Conflict: true, Msg: "Benchmark is active; wait for it to finish or abort first.", Data: (object)null);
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
            else if (method == "GET" && path == "/alloc/status")
            {
                payload = await _mainThread.RunAsync(() => _alloc.GetStatus()).ConfigureAwait(false);
            }
            else if (method == "POST" && path == "/alloc/stop")
            {
                payload = await _mainThread.RunAsync(() => _alloc.StopEarly()).ConfigureAwait(false);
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
        catch (Exception ex)
        {
            statusCode = 500;
            payload = new { error = ex.Message, exception = ex.GetType().FullName };
        }

        var envelope = new
        {
            ok = statusCode >= 200 && statusCode < 300,
            qpc_ticks = QpcClock.Now(),
            qpc_freq = QpcClock.Frequency,
            data = statusCode >= 200 && statusCode < 300 ? payload : null,
            error = statusCode >= 200 && statusCode < 300 ? null : payload
        };

        bool writeOk = false;
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(envelope, Formatting.None, ResponseJsonSettings));
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            writeOk = true;
        }
        catch
        {
            // Client disconnected or serialization/write failed.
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

    private static JObject ReadBodyJson(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return new JObject();
        if (req.ContentLength64 > MaxRequestBodyBytes)
        {
            throw new ArgumentException($"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.");
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = req.InputStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxRequestBodyBytes)
            {
                throw new ArgumentException($"Request body exceeds maximum allowed size of {MaxRequestBodyBytes} bytes.");
            }
            ms.Write(buffer, 0, read);
        }

        if (total == 0) return new JObject();
        Encoding encoding = ResolveRequestEncoding(req);
        string text = encoding.GetString(ms.GetBuffer(), 0, total);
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
